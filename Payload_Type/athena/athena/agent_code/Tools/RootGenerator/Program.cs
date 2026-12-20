using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

namespace RootGenerator
{
    internal sealed class TypeRootEntry
    {
        public HashSet<string> Methods { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Fields { get; } = new(StringComparer.Ordinal);
    }

    internal static class Program
    {
        private static readonly HashSet<string> ExcludedProjectDirs = new(StringComparer.OrdinalIgnoreCase)
        {
            "AthenaCore",
            "Tests",
            "Tools",
            "Obfuscator",
            "bin",
            "obj",
        };

        // Compiler/debugger/COM attributes intentionally stripped by the .NET trimmer (IL2045).
        private static readonly HashSet<string> ExcludedAttributeTypes = new(StringComparer.Ordinal)
        {
            "System.Diagnostics.DebuggableAttribute",
            "System.Diagnostics.DebuggerBrowsableAttribute",
            "System.Diagnostics.DebuggerDisplayAttribute",
            "System.Diagnostics.DebuggerHiddenAttribute",
            "System.Diagnostics.DebuggerNonUserCodeAttribute",
            "System.Diagnostics.DebuggerStepThroughAttribute",
            "System.Diagnostics.DebuggerTypeProxyAttribute",
            "System.Runtime.InteropServices.InterfaceTypeAttribute",
        };

        // Windows-only or platform-specific BCL assemblies that do not exist in every RID's runtime pack.
        private static readonly HashSet<string> PlatformSpecificAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft.Win32.Registry",
            "System.Security.Principal.Windows",
            "System.Security.AccessControl",
            "System.Threading.AccessControl",
            "System.IO.Pipes.AccessControl",
            "System.IO.FileSystem.AccessControl",
        };

        public static int Main(string[] args)
        {
            string? agentCodeDir = null;
            string? dllDir = null;
            string? outputPath = null;
            bool includePlatformAssemblies = false;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--agent-code" when i + 1 < args.Length:
                        agentCodeDir = args[++i];
                        break;
                    case "--dll-dir" when i + 1 < args.Length:
                        dllDir = args[++i];
                        break;
                    case "--output" when i + 1 < args.Length:
                        outputPath = args[++i];
                        break;
                    case "--include-platform":
                        includePlatformAssemblies = true;
                        break;
                    default:
                        Console.Error.WriteLine($"Unknown argument: {args[i]}");
                        return 1;
                }
            }

            if (string.IsNullOrWhiteSpace(agentCodeDir) || string.IsNullOrWhiteSpace(dllDir) || string.IsNullOrWhiteSpace(outputPath))
            {
                Console.Error.WriteLine("Usage: RootGenerator --agent-code <dir> --dll-dir <dir> --output <Roots.xml> [--include-platform]");
                return 1;
            }

            HashSet<string> bclAssemblies = DiscoverBclAssemblies(includePlatformAssemblies);
            HashSet<string> pluginNames = DiscoverPluginNames(agentCodeDir);
            List<string> pluginDlls = ResolvePluginDlls(dllDir, pluginNames);

            if (pluginDlls.Count == 0)
            {
                Console.Error.WriteLine($"No plugin DLLs found in '{dllDir}' matching {pluginNames.Count} plugin projects.");
                return 1;
            }

            var roots = new Dictionary<string, Dictionary<string, TypeRootEntry>>(StringComparer.Ordinal);
            foreach (string dllPath in pluginDlls)
            {
                ScanAssembly(dllPath, bclAssemblies, roots);
            }

            XDocument doc = BuildXml(roots, pluginDlls.Count);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            doc.Save(outputPath);

            int totalTypes = roots.Values.Sum(t => t.Count);
            int totalMethods = roots.Values.Sum(t => t.Values.Sum(e => e.Methods.Count));
            int totalFields = roots.Values.Sum(t => t.Values.Sum(e => e.Fields.Count));
            Console.WriteLine(
                $"Generated {outputPath} from {pluginDlls.Count} plugins: " +
                $"{roots.Count} BCL assemblies, {totalTypes} types, {totalMethods} methods, {totalFields} fields.");
            return 0;
        }

        private static HashSet<string> DiscoverBclAssemblies(bool includePlatformAssemblies)
        {
            string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)
                ?? throw new InvalidOperationException("Could not determine .NET runtime directory.");

            var assemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(runtimeDir, "*.dll"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!includePlatformAssemblies && PlatformSpecificAssemblies.Contains(name))
                {
                    continue;
                }

                assemblies.Add(name);
            }

            return assemblies;
        }

        private static HashSet<string> DiscoverPluginNames(string agentCodeDir)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in Directory.EnumerateDirectories(agentCodeDir))
            {
                string dirName = Path.GetFileName(dir);
                if (ExcludedProjectDirs.Contains(dirName) || dirName.StartsWith("Agent.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string csproj in Directory.EnumerateFiles(dir, "*.csproj"))
                {
                    names.Add(Path.GetFileNameWithoutExtension(csproj));
                }
            }

            return names;
        }

        private static List<string> ResolvePluginDlls(string dllDir, HashSet<string> pluginNames)
        {
            var dlls = new List<string>();
            foreach (string file in Directory.EnumerateFiles(dllDir, "*.dll"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (pluginNames.Contains(name))
                {
                    dlls.Add(file);
                }
            }

            dlls.Sort(StringComparer.OrdinalIgnoreCase);
            return dlls;
        }

        private static void ScanAssembly(
            string dllPath,
            HashSet<string> bclAssemblies,
            Dictionary<string, Dictionary<string, TypeRootEntry>> roots)
        {
            using FileStream fs = File.OpenRead(dllPath);
            using var peReader = new PEReader(fs);
            if (!peReader.HasMetadata)
            {
                return;
            }

            MetadataReader reader = peReader.GetMetadataReader();
            var typeProvider = new MetadataTypeNameProvider(bclAssemblies);

            // 1. Collect all MemberRefs (methods, constructors, properties, events, fields).
            foreach (MemberReferenceHandle handle in reader.MemberReferences)
            {
                MemberReference memberRef = reader.GetMemberReference(handle);
                string memberName = reader.GetString(memberRef.Name);
                MemberReferenceKind kind = memberRef.GetKind();

                if (memberRef.Parent.Kind == HandleKind.TypeReference)
                {
                    var target = ResolveTypeRef(reader, (TypeReferenceHandle)memberRef.Parent, bclAssemblies);
                    if (target is not null)
                    {
                        AddMember(roots, target.Value.Assembly, target.Value.TypeName, kind, memberName);
                    }
                }
                else if (memberRef.Parent.Kind == HandleKind.TypeSpecification)
                {
                    TypeSpecification spec = reader.GetTypeSpecification((TypeSpecificationHandle)memberRef.Parent);
                    var decoded = spec.DecodeSignature(typeProvider, genericContext: 0);
                    if (decoded.Primary is not null)
                    {
                        AddMember(roots, decoded.Primary.Value.Assembly, decoded.Primary.Value.TypeName, kind, memberName);
                    }

                    foreach (var arg in decoded.Additional)
                    {
                        EnsureType(roots, arg.Assembly, arg.TypeName);
                    }
                }
            }

            // 2. Ensure every directly referenced BCL TypeRef is preserved (enums, caught exceptions, attributes, structs).
            foreach (TypeReferenceHandle handle in reader.TypeReferences)
            {
                var resolved = ResolveTypeRef(reader, handle, bclAssemblies);
                if (resolved is not null)
                {
                    EnsureType(roots, resolved.Value.Assembly, resolved.Value.TypeName);
                }
            }
        }

        internal static (string Assembly, string TypeName)? ResolveTypeRef(
            MetadataReader reader,
            TypeReferenceHandle handle,
            HashSet<string> bclAssemblies)
        {
            TypeReference typeRef = reader.GetTypeReference(handle);
            string name = reader.GetString(typeRef.Name);
            string ns = reader.GetString(typeRef.Namespace);
            string localName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";

            EntityHandle scope = typeRef.ResolutionScope;
            if (scope.Kind == HandleKind.TypeReference)
            {
                var parent = ResolveTypeRef(reader, (TypeReferenceHandle)scope, bclAssemblies);
                if (parent is null)
                {
                    return null;
                }

                // ILLink descriptor uses '/' for nested types.
                return (parent.Value.Assembly, $"{parent.Value.TypeName}/{name}");
            }

            if (scope.Kind != HandleKind.AssemblyReference)
            {
                return null;
            }

            AssemblyReference asmRef = reader.GetAssemblyReference((AssemblyReferenceHandle)scope);
            string asmName = reader.GetString(asmRef.Name);
            if (!bclAssemblies.Contains(asmName) || ExcludedAttributeTypes.Contains(localName))
            {
                return null;
            }

            return (asmName, localName);
        }

        private static TypeRootEntry EnsureType(
            Dictionary<string, Dictionary<string, TypeRootEntry>> roots,
            string assemblyName,
            string typeName)
        {
            if (!roots.TryGetValue(assemblyName, out var types))
            {
                types = new Dictionary<string, TypeRootEntry>(StringComparer.Ordinal);
                roots[assemblyName] = types;
            }

            if (!types.TryGetValue(typeName, out var entry))
            {
                entry = new TypeRootEntry();
                types[typeName] = entry;
            }

            return entry;
        }

        private static void AddMember(
            Dictionary<string, Dictionary<string, TypeRootEntry>> roots,
            string assemblyName,
            string typeName,
            MemberReferenceKind kind,
            string memberName)
        {
            TypeRootEntry entry = EnsureType(roots, assemblyName, typeName);
            if (kind == MemberReferenceKind.Method)
            {
                entry.Methods.Add(memberName);
            }
            else if (kind == MemberReferenceKind.Field)
            {
                entry.Fields.Add(memberName);
            }
        }

        private static XDocument BuildXml(
            Dictionary<string, Dictionary<string, TypeRootEntry>> roots,
            int pluginCount)
        {
            var linker = new XElement("linker",
                new XComment(
                    $" Auto-generated by Tools/RootGenerator from {pluginCount} Athena plugins. " +
                    "Preserves only the BCL types/members referenced by hot-loadable Athena plugins. "));

            foreach (var asmEntry in roots.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
            {
                var asmEl = new XElement("assembly", new XAttribute("fullname", asmEntry.Key));
                foreach (var typeEntry in asmEntry.Value.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
                {
                    TypeRootEntry members = typeEntry.Value;
                    if (members.Methods.Count == 0 && members.Fields.Count == 0)
                    {
                        asmEl.Add(new XElement(
                            "type",
                            new XAttribute("fullname", typeEntry.Key),
                            new XAttribute("preserve", "nothing")));
                        continue;
                    }

                    var typeEl = new XElement("type", new XAttribute("fullname", typeEntry.Key));
                    foreach (string method in members.Methods.OrderBy(m => m, StringComparer.Ordinal))
                    {
                        typeEl.Add(new XElement("method", new XAttribute("name", method)));
                    }

                    foreach (string field in members.Fields.OrderBy(f => f, StringComparer.Ordinal))
                    {
                        typeEl.Add(new XElement("field", new XAttribute("name", field)));
                    }

                    asmEl.Add(typeEl);
                }

                linker.Add(asmEl);
            }

            return new XDocument(linker);
        }
    }

    internal readonly record struct DecodedType(
        (string Assembly, string TypeName)? Primary,
        ImmutableArray<(string Assembly, string TypeName)> Additional)
    {
        public static DecodedType Empty => new(null, ImmutableArray<(string, string)>.Empty);
    }

    internal sealed class MetadataTypeNameProvider : ISignatureTypeProvider<DecodedType, int>
    {
        private readonly HashSet<string> _bclAssemblies;

        public MetadataTypeNameProvider(HashSet<string> bclAssemblies)
        {
            _bclAssemblies = bclAssemblies;
        }

        public DecodedType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var resolved = Program.ResolveTypeRef(reader, handle, _bclAssemblies);
            return new DecodedType(resolved, ImmutableArray<(string, string)>.Empty);
        }

        public DecodedType GetGenericInstantiation(DecodedType genericType, ImmutableArray<DecodedType> typeArguments)
        {
            var builder = ImmutableArray.CreateBuilder<(string, string)>();
            builder.AddRange(genericType.Additional);
            foreach (DecodedType arg in typeArguments)
            {
                if (arg.Primary is not null)
                {
                    builder.Add(arg.Primary.Value);
                }

                builder.AddRange(arg.Additional);
            }

            return new DecodedType(genericType.Primary, builder.ToImmutable());
        }

        private static DecodedType DemotePrimary(DecodedType inner)
        {
            if (inner.Primary is null)
            {
                return inner;
            }

            return new DecodedType(null, inner.Additional.Add(inner.Primary.Value));
        }

        public DecodedType GetSZArrayType(DecodedType elementType) => DemotePrimary(elementType);
        public DecodedType GetArrayType(DecodedType elementType, ArrayShape shape) => DemotePrimary(elementType);
        public DecodedType GetByReferenceType(DecodedType elementType) => DemotePrimary(elementType);
        public DecodedType GetPointerType(DecodedType elementType) => DemotePrimary(elementType);
        public DecodedType GetPinnedType(DecodedType elementType) => elementType;
        public DecodedType GetModifiedType(DecodedType modifier, DecodedType unmodifiedType, bool isRequired) => unmodifiedType;
        public DecodedType GetFunctionPointerType(MethodSignature<DecodedType> signature) => DecodedType.Empty;
        public DecodedType GetGenericMethodParameter(int genericContext, int index) => DecodedType.Empty;
        public DecodedType GetGenericTypeParameter(int genericContext, int index) => DecodedType.Empty;
        public DecodedType GetPrimitiveType(PrimitiveTypeCode typeCode) => DecodedType.Empty;
        public DecodedType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => DecodedType.Empty;
        public DecodedType GetTypeFromSpecification(MetadataReader reader, int genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}
