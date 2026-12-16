using Agent.Models;
using IronPython.Hosting;
using IronPython.Modules;
using Microsoft.Scripting;
using Microsoft.Scripting.Hosting;
using System.Text;

namespace Agent.Managers
{
    public class PythonManager : IPythonManager
    {
        private readonly object _libLock = new();
        private readonly List<byte[]> loaded_libraries = new();

        public string ExecuteScript(string script, string[] args)
        {
            if (string.IsNullOrEmpty(script))
            {
                return string.Empty;
            }

            ScriptRuntime? runtime = null;
            using var stdOut = new MemoryStream();

            try
            {
                runtime = IronPython.Hosting.Python.CreateRuntime();

                runtime.IO.SetErrorOutput(stdOut, Encoding.UTF8);
                runtime.IO.SetOutput(stdOut, Encoding.UTF8);

                ScriptEngine engine = IronPython.Hosting.Python.GetEngine(runtime);
                ScriptScope sysScope = engine.GetSysModule();
                dynamic metaPath = sysScope.GetVariable("meta_path");

                byte[][] libraries;
                lock (_libLock)
                {
                    libraries = loaded_libraries.ToArray();
                }

                foreach (byte[] lib in libraries)
                {
                    if (ByteArrayMetaPathImporter.TryCreate(lib, out ByteArrayMetaPathImporter? importer) && importer is not null)
                    {
                        metaPath.Add(importer);
                    }
                }

                sysScope.SetVariable("meta_path", metaPath);
                sysScope.SetVariable("argv", args ?? Array.Empty<string>());

                ScriptSource ss = engine.CreateScriptSourceFromString(script, SourceCodeKind.AutoDetect);
                ss.Execute();

                return Encoding.UTF8.GetString(stdOut.ToArray());
            }
            catch (Exception e)
            {
                return "Error executing python: " + Environment.NewLine + e.ToString();
            }
            finally
            {
                try
                {
                    runtime?.Shutdown();
                }
                catch
                {
                }
            }
        }

        public Task<string> ExecuteScriptAsync(string[] args, string script)
        {
            return Task.Run(() => ExecuteScript(script, args));
        }

        public bool LoadPyLib(byte[] bytes)
        {
            if (bytes is null || bytes.Length == 0)
            {
                return false;
            }

            lock (_libLock)
            {
                loaded_libraries.Add(bytes);
            }

            return true;
        }

        public bool ClearPyLib()
        {
            lock (_libLock)
            {
                loaded_libraries.Clear();
            }

            return true;
        }
    }
}
