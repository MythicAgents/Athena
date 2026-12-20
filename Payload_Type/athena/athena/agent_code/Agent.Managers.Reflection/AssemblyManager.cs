using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Agent.Managers
{
    public class AssemblyManager : IAssemblyManager
    {
        private const int LoadContextNameLength = 10;

        private readonly ConcurrentDictionary<string, IPlugin> loadedPlugins = new();
        private readonly AssemblyLoadContext loadContext = new(Misc.RandomString(LoadContextNameLength));
        private readonly IReadOnlyDictionary<string, Func<IMessageManager, IAgentConfig, ILogger, ITokenManager, ISpawner, IPythonManager, IPlugin>>? bakedPluginFactories;
        private ILogger logger { get; set; }
        private IMessageManager messageManager { get; set; }
        private IAgentConfig agentConfig { get; set; }
        private ITokenManager tokenManager { get; set; }
        private ISpawner spawner { get; set; }
        private IPythonManager pythonManager { get; set; }

        public AssemblyManager(
            IMessageManager messageManager,
            ILogger logger,
            IAgentConfig agentConfig,
            ITokenManager tokenManager,
            ISpawner spawner,
            IPythonManager pythonManager,
            IReadOnlyDictionary<string, Func<IMessageManager, IAgentConfig, ILogger, ITokenManager, ISpawner, IPythonManager, IPlugin>>? bakedPluginFactories = null)
        {
            this.logger = logger;
            this.messageManager = messageManager;
            this.agentConfig = agentConfig;
            this.tokenManager = tokenManager;
            this.spawner = spawner;
            this.pythonManager = pythonManager;
            this.bakedPluginFactories = bakedPluginFactories;
        }

        private bool TryLoadPlugin(string name, out IPlugin? plugOut)
        {
            plugOut = null;
            if (this.bakedPluginFactories is not null && this.bakedPluginFactories.TryGetValue(name, out var factory))
            {
                try
                {
                    IPlugin created = factory(messageManager, agentConfig, logger, tokenManager, spawner, pythonManager);
                    plugOut = this.loadedPlugins.GetOrAdd(name, created);
                    if (!string.Equals(created.Name, name, StringComparison.Ordinal))
                    {
                        this.loadedPlugins.TryAdd(created.Name, plugOut);
                    }

                    return true;
                }
                catch (Exception e)
                {
                    this.logger?.Debug($"Failed to create baked-in plugin '{name}': {e.Message}");
                    return false;
                }
            }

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

        /// <summary>
        /// Searches assemblies dynamically loaded into the plugin <see cref="AssemblyLoadContext"/> for a concrete
        /// implementation of <typeparamref name="T"/> with a parameterless constructor.
        /// </summary>
        public T? TryCreateLoadedService<T>() where T : class
        {
            foreach (Assembly asm in this.loadContext.Assemblies)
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
                    if (!t.IsClass || t.IsAbstract || !typeof(T).IsAssignableFrom(t))
                    {
                        continue;
                    }

                    try
                    {
                        if (Activator.CreateInstance(t) is T instance)
                        {
                            return instance;
                        }
                    }
                    catch (Exception e)
                    {
                        this.logger?.Debug($"Failed to create service '{t.FullName}': {e.Message}");
                    }
                }
            }

            return null;
        }

        private bool IsAssemblyLoadedInContext(string simpleName)
        {
            foreach (Assembly asm in this.loadContext.Assemblies)
            {
                if (string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static string? TryReadAssemblySimpleName(byte[] assemblyBytes)
        {
            try
            {
                using var ms = new MemoryStream(assemblyBytes, writable: false);
                using var peReader = new PEReader(ms);
                if (!peReader.HasMetadata)
                {
                    return null;
                }

                MetadataReader reader = peReader.GetMetadataReader();
                if (!reader.IsAssembly)
                {
                    return null;
                }

                return reader.GetString(reader.GetAssemblyDefinition().Name);
            }
            catch
            {
                return null;
            }
        }

        public bool LoadAssemblyAsync(string task_id, byte[] buf)
        {
            if (buf is null || buf.Length == 0)
            {
                messageManager.WriteError(task_id, "Assembly buffer is empty.", "empty_buffer");
                return false;
            }

            try
            {
                if (this.RejectIncompatibleAssembly(buf, task_id, requireContract: false, completeTask: true))
                {
                    return false;
                }

                string? simpleName = TryReadAssemblySimpleName(buf);
                if (!string.IsNullOrEmpty(simpleName) && IsAssemblyLoadedInContext(simpleName))
                {
                    messageManager.WriteJson(
                        task_id,
                        new LoadAssemblyResultOutput { Loaded = true },
                        StructuredOutputJsonContext.Default.LoadAssemblyResultOutput);
                    return true;
                }

                using var ms = new MemoryStream(buf);
                this.loadContext.LoadFromStream(ms);

                messageManager.WriteJson(
                    task_id,
                    new LoadAssemblyResultOutput { Loaded = true },
                    StructuredOutputJsonContext.Default.LoadAssemblyResultOutput);
                return true;
            }
            catch (Exception e)
            {
                messageManager.WriteError(task_id, e.ToString(), "load_error");
            }

            return false;
        }

        public bool LoadPluginAsync(string task_id, string pluginName, byte[] buf)
        {
            return LoadPluginAsync(task_id, pluginName, buf, out _);
        }

        public bool LoadPluginAsync(string task_id, string pluginName, byte[] buf, out string? error)
        {
            error = null;
            if (string.IsNullOrEmpty(pluginName) || buf is null || buf.Length == 0)
            {
                this.logger?.Debug($"Invalid plugin load request for '{pluginName}'.");
                error = $"Invalid plugin load request for '{pluginName}'.";
                return false;
            }

            if (this.loadedPlugins.ContainsKey(pluginName))
            {
                this.logger?.Debug($"Plugin '{pluginName}' is already loaded.");
                error = "Plugin already loaded.";
                return false;
            }

            try
            {
                string? problem = AgentBuildSeed.CompatibilityProblem(buf, requireContract: true);
                if (problem is not null)
                {
                    this.logger?.Debug($"Rejected incompatible assembly: {problem}");
                    error = problem;
                    return false;
                }

                using var ms = new MemoryStream(buf);
                Assembly loadedAssembly = this.loadContext.LoadFromStream(ms);
                if (this.ParseAssemblyForPlugin(loadedAssembly))
                {
                    return true;
                }

                error = $"No valid plugin implementation found in assembly for '{pluginName}'.";
                return false;
            }
            catch (Exception e)
            {
                this.logger?.Debug($"Failed to load plugin '{pluginName}': {e}");
                error = e.Message;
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
            this.messageManager.WriteError(task_id, problem, "incompatible_assembly", completed: completeTask);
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
