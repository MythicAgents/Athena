using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using IronPython.Runtime;
using IronPython.Runtime.Exceptions;
using IronPython.Runtime.Operations;
using Microsoft.Scripting;
using Microsoft.Scripting.Runtime;

namespace IronPython.Modules
{
    /// <summary>
    /// Implements a resource-based meta_path importer as described in PEP 302.
    /// </summary>
    [PythonType]
    [Obfuscation(Exclude = true, ApplyToMembers = true)]
    public class ByteArrayMetaPathImporter
    {
        private readonly PackedByteLoader _loader;
        private readonly IDictionary<string, string> _unpackedLibrary;
        private readonly string? _unpackingError;

        private static readonly Dictionary<string, ModuleCodeType> SearchOrder = new()
        {
            { Path.DirectorySeparatorChar + "__init__.py", ModuleCodeType.Package | ModuleCodeType.Source },
            { ".py", ModuleCodeType.Source },
        };

        [Flags]
        private enum ModuleCodeType
        {
            Source = 0,
            Package = 1,
        }

        /// <summary>
        /// Instantiates a new meta_path importer using an in-memory ZIP archive.
        /// </summary>
        /// <param name="fromBytes">Raw ZIP archive bytes.</param>
        public ByteArrayMetaPathImporter(byte[] fromBytes)
        {
            _loader = new PackedByteLoader(fromBytes);

            if (_loader.LoadZipDirectory(out IDictionary<string, string>? library, out _unpackingError) && library is not null)
            {
                _unpackedLibrary = library;
                return;
            }

            _unpackedLibrary = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        private ByteArrayMetaPathImporter(PackedByteLoader loader, IDictionary<string, string> unpackedLibrary)
        {
            _loader = loader;
            _unpackedLibrary = unpackedLibrary;
            _unpackingError = null;
        }

        internal bool IsValid => string.IsNullOrEmpty(_unpackingError);

        internal static bool TryCreate(byte[] fromBytes, out ByteArrayMetaPathImporter? importer)
        {
            var loader = new PackedByteLoader(fromBytes);
            if (!loader.LoadZipDirectory(out IDictionary<string, string>? library, out _) || library is null)
            {
                importer = null;
                return false;
            }

            importer = new ByteArrayMetaPathImporter(loader, library);
            return true;
        }

        [Documentation(
            @"find_module(fullname, path=None) -> self or None.

Search for a module specified by 'fullname'. 'fullname' must be the
fully qualified (dotted) module name. It returns the importer
instance itself if the module was found, or None if it wasn't.
The optional 'path' argument is ignored -- it's there for compatibility
with the importer protocol."
            )]
        public object? find_module(CodeContext context, string fullname, params object[] args)
        {
            string packedName = MakeFilename(fullname);
            if (string.IsNullOrEmpty(packedName))
            {
                return null;
            }

            foreach (KeyValuePair<string, ModuleCodeType> entry in SearchOrder)
            {
                string temp = packedName + entry.Key;
                if (_unpackedLibrary.ContainsKey(temp))
                {
                    return this;
                }
            }

            return null;
        }

        [Documentation(
            @"load_module(fullname) -> module.

Load the module specified by 'fullname'. 'fullname' must be the
fully qualified (dotted) module name. It returns the imported
module, or raises ImportError if it wasn't found."
            )]
        public object? load_module(CodeContext context, string fullname)
        {
            PythonContext langContext = context.LanguageContext;
            var modules = typeof(PythonContext)
                .GetProperty("SystemStateModules", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(langContext) as IDictionary<object, object>;

            if (modules is null)
            {
                return null;
            }

            if (modules.TryGetValue(fullname, out object? module))
            {
                return module;
            }

            byte[]? code = GetModuleCode(fullname, out bool ispackage, out string modpath);
            if (code is null)
            {
                return null;
            }

            var provider = new CustomMemoryStreamContentProvider(langContext, code, modpath);
            dynamic mod = langContext.CompileModule(
                modpath,
                fullname,
                new SourceUnit(langContext, provider, modpath, SourceCodeKind.File),
                ModuleOptions.None,
                out ScriptCode script);

            // IronPython calls find_module/load_module dynamically; [Obfuscation(Exclude = true, ApplyToMembers = true)]
            // on ByteArrayMetaPathImporter keeps those Python protocol members intact in obfuscated builds.
            var dict = mod.__dict__;
            dict.Add("__name__", fullname);
            dict.Add("__loader__", this);
            dict.Add("__package__", null);
            dict.Add("__file__", "<resource>");

            if (ispackage)
            {
                dict.Add("__path__", new PythonList());
            }

            modules.Add(fullname, mod);
            try
            {
                script.Run(mod.Scope);
            }
            catch (Exception)
            {
                modules.Remove(fullname);
                throw;
            }

            return mod;
        }

        private byte[]? GetModuleCode(string fullname, out bool ispackage, out string modpath)
        {
            string path = MakeFilename(fullname);
            ispackage = false;
            modpath = string.Empty;

            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            foreach (KeyValuePair<string, ModuleCodeType> entry in SearchOrder)
            {
                string temp = path + entry.Key;
                if (!_unpackedLibrary.TryGetValue(temp, out string? rawEntryName))
                {
                    continue;
                }

                ispackage = (entry.Value & ModuleCodeType.Package) == ModuleCodeType.Package;
                byte[]? code = GetData(rawEntryName);
                if (code is null)
                {
                    continue;
                }

                modpath = temp;
                return code;
            }

            throw MakeError("can't find module '{0}'", fullname);
        }

        private byte[] GetData(string rawEntryName)
        {
            if (!_loader.GetData(rawEntryName, out byte[]? result, out string? unpackingError) || result is null)
            {
                throw MakeError(unpackingError ?? "Failed to read ZIP entry.");
            }

            return result;
        }

        private static Exception MakeError(params object[] args)
        {
            return PythonOps.CreateThrowable(PythonExceptions.ImportError, args);
        }

        private static string MakeFilename(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }

            return name.Replace('.', Path.DirectorySeparatorChar);
        }

        private sealed class PackedByteLoader
        {
            private readonly byte[] _zipBytes;

            public PackedByteLoader(byte[] zipBytes)
            {
                _zipBytes = zipBytes;
            }

            public bool LoadZipDirectory(
                out IDictionary<string, string>? files,
                out string? unpackingError)
            {
                files = null;
                unpackingError = null;

                if (_zipBytes is null || _zipBytes.Length == 0)
                {
                    unpackingError = "Can't read ZIP resource: Empty Resource.";
                    return false;
                }

                try
                {
                    using var stream = new MemoryStream(_zipBytes, writable: false);
                    using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

                    var entries = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            continue;
                        }

                        string normalizedName = NormalizeEntryName(entry.FullName);
                        entries[normalizedName] = entry.FullName;
                    }

                    files = entries;
                    return true;
                }
                catch (Exception exception)
                {
                    unpackingError = $"{exception.GetType().Name}: {exception.Message}";
                    return false;
                }
            }

            public bool GetData(string rawEntryName, out byte[]? result, out string? unpackingError)
            {
                result = null;
                unpackingError = null;

                if (_zipBytes is null || _zipBytes.Length == 0)
                {
                    unpackingError = "Resource not found.";
                    return false;
                }

                try
                {
                    using var stream = new MemoryStream(_zipBytes, writable: false);
                    using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

                    ZipArchiveEntry? entry = archive.GetEntry(rawEntryName);
                    if (entry is null)
                    {
                        unpackingError = $"Entry '{rawEntryName}' not found in ZIP resource.";
                        return false;
                    }

                    using Stream entryStream = entry.Open();
                    using var output = new MemoryStream();
                    entryStream.CopyTo(output);
                    result = output.ToArray();
                    return true;
                }
                catch (Exception exception)
                {
                    unpackingError = $"{exception.GetType().Name}: {exception.Message}";
                    return false;
                }
            }

            private static string NormalizeEntryName(string fullName)
            {
                return fullName
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);
            }
        }
    }
}