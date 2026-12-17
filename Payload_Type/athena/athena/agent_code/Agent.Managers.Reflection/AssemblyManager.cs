using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;

namespace Agent.Managers
{
    public class AssemblyManager : IAssemblyManager
    {
        private const int LoadContextNameLength = 10;

        private readonly ConcurrentDictionary<string, IPlugin> loadedPlugins = new();
        private readonly AssemblyLoadContext loadContext = new(Misc.RandomString(LoadContextNameLength));
        private ILogger logger { get; set; }
        private IMessageManager messageManager { get; set; }
        private IAgentConfig agentConfig { get; set; }
        private ITokenManager tokenManager { get; set; }
        private ISpawner spawner { get; set; }
        private IPythonManager pythonManager { get; set; }

        public AssemblyManager(IMessageManager messageManager, ILogger logger, IAgentConfig agentConfig, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.logger = logger;
            this.messageManager = messageManager;
            this.agentConfig = agentConfig;
            this.tokenManager = tokenManager;
            this.spawner = spawner;
            this.pythonManager = pythonManager;
        }

        private bool TryLoadPlugin(string name, out IPlugin? plugOut)
        {
            plugOut = null;
            try
            {
                string assemblyName = AgentBuildInfo.CommandAssemblies.GetValueOrDefault(name, name);
                Assembly tasksAsm = Assembly.Load($"{assemblyName}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
                if (ParseAssemblyForPlugin(tasksAsm))
                {
                    return this.loadedPlugins.TryGetValue(name, out plugOut);
                }
            }
            catch (Exception e)
            {
                this.logger?.Debug($"Failed to load plugin assembly '{name}': {e.Message}");
            }

            return false;
        }

        public bool LoadAssemblyAsync(string task_id, byte[] buf)
        {
            if (buf is null || buf.Length == 0)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    task_id = task_id,
                    completed = true,
                    user_output = "Assembly buffer is empty.",
                    status = "error",
                });
                return false;
            }

            try
            {
                if (this.RejectIncompatibleAssembly(buf, task_id, requireContract: false, completeTask: true))
                {
                    return false;
                }

                using var ms = new MemoryStream(buf);
                this.loadContext.LoadFromStream(ms);

                messageManager.AddTaskResponse(new TaskResponse
                {
                    task_id = task_id,
                    user_output = "Loaded.",
                    completed = true
                });
                return true;
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    task_id = task_id,
                    completed = true,
                    user_output = e.ToString(),
                    status = "error",
                });
            }

            return false;
        }

        public bool LoadPluginAsync(string task_id, string pluginName, byte[] buf)
        {
            if (string.IsNullOrEmpty(pluginName) || buf is null || buf.Length == 0)
            {
                this.logger?.Debug($"Invalid plugin load request for '{pluginName}'.");
                return false;
            }

            if (this.loadedPlugins.ContainsKey(pluginName))
            {
                this.logger?.Debug($"Plugin '{pluginName}' is already loaded.");
                this.messageManager.WriteLine("Plugin already loaded.", task_id, false, "error");
                return false;
            }

            try
            {
                if (this.RejectIncompatibleAssembly(buf, task_id, requireContract: true, completeTask: false))
                {
                    return false;
                }

                using var ms = new MemoryStream(buf);
                Assembly loadedAssembly = this.loadContext.LoadFromStream(ms);
                return this.ParseAssemblyForPlugin(loadedAssembly);
            }
            catch (Exception e)
            {
                this.logger?.Debug($"Failed to load plugin '{pluginName}': {e}");
                this.messageManager.WriteLine(e.Message, task_id, false, "error");
            }

            return false;
        }

        /// <summary>
        /// Inspects raw assembly bytes before loading into <see cref="loadContext"/> and rejects assemblies
        /// that cannot run in this payload (obfuscated plugins in an unobfuscated payload or the reverse).
        /// Returns false when the assembly is compatible.
        /// </summary>
        private bool RejectIncompatibleAssembly(byte[] assemblyBytes, string task_id, bool requireContract, bool completeTask)
        {
            string? problem = AgentBuildSeed.CompatibilityProblem(assemblyBytes, requireContract);
            if (problem is null)
            {
                return false;
            }

            this.logger?.Debug($"Rejected incompatible assembly: {problem}");
            this.messageManager.WriteLine(problem, task_id, completeTask, "error");
            return true;
        }

        private bool ParseAssemblyForPlugin(Assembly asm)
        {
            IEnumerable<Type> types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t is not null)!;
            }

            foreach (Type t in types)
            {
                if (!t.IsClass || t.IsAbstract || !typeof(IPlugin).IsAssignableFrom(t))
                {
                    continue;
                }

                if (Activator.CreateInstance(t, messageManager, agentConfig, logger, tokenManager, spawner, pythonManager) is IPlugin plug)
                {
                    this.loadedPlugins.GetOrAdd(plug.Name, plug);
                    return true;
                }
            }

            return false;
        }

        public bool TryGetPlugin<T>(string name, out T? plugin) where T : IPlugin
        {
            if (loadedPlugins.TryGetValue(name, out IPlugin? plug) || this.TryLoadPlugin(name, out plug))
            {
                if (plug is T typedPlugin)
                {
                    plugin = typedPlugin;
                    return true;
                }
            }

            plugin = default;
            return false;
        }
    }
}
