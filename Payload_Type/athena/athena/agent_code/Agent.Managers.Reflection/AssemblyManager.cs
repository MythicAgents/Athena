using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;

namespace Agent.Managers
{
    /// <summary>
    /// Manages loading third-party dependency assemblies and <see cref="IPlugin"/> implementations
    /// into an isolated <see cref="AssemblyLoadContext"/>, alongside statically baked-in plugin factories.
    /// </summary>
    public class AssemblyManager : IAssemblyManager
    {
        private const int LoadContextNameLength = 10;

        private static readonly string ContractAssemblyName = typeof(IPlugin).Assembly.GetName().Name!;
        private static readonly Type[] PluginConstructorSignature =
        [
            typeof(IMessageManager),
            typeof(IAgentConfig),
            typeof(ILogger),
            typeof(ITokenManager),
            typeof(ISpawner),
            typeof(IPythonManager),
        ];

        private readonly ConcurrentDictionary<string, IPlugin> loadedPlugins = new(StringComparer.Ordinal);
        private readonly AssemblyLoadContext loadContext = new(Misc.RandomString(LoadContextNameLength));
        private readonly Lock loadLock = new();
        private readonly IReadOnlyDictionary<string, PluginFactory>? bakedPluginFactories;
        private readonly ILogger logger;
        private readonly IMessageManager messageManager;
        private readonly IAgentConfig agentConfig;
        private readonly ITokenManager tokenManager;
        private readonly ISpawner spawner;
        private readonly IPythonManager pythonManager;

        /// <summary>
        /// Creates a new <see cref="AssemblyManager"/>.
        /// When <paramref name="bakedPluginFactories"/> is non-null, unknown plugins will not fall back to
        /// probing the local filesystem via <see cref="Assembly.Load(AssemblyName)"/>.
        /// </summary>
        public AssemblyManager(
            IMessageManager messageManager,
            ILogger logger,
            IAgentConfig agentConfig,
            ITokenManager tokenManager,
            ISpawner spawner,
            IPythonManager pythonManager,
            IReadOnlyDictionary<string, PluginFactory>? bakedPluginFactories = null)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(agentConfig);
            ArgumentNullException.ThrowIfNull(tokenManager);
            ArgumentNullException.ThrowIfNull(spawner);
            ArgumentNullException.ThrowIfNull(pythonManager);

            this.messageManager = messageManager;
            this.logger = logger;
            this.agentConfig = agentConfig;
            this.tokenManager = tokenManager;
            this.spawner = spawner;
            this.pythonManager = pythonManager;
            this.bakedPluginFactories = bakedPluginFactories;
        }

        /// <summary>
        /// Loads a dependency assembly into the plugin <see cref="AssemblyLoadContext"/> if not already present.
        /// </summary>
        public bool LoadAssembly(byte[] buf, out string? error, out string? errorCode)
        {
            error = null;
            errorCode = null;
            if (buf is not { Length: > 0 })
            {
                error = "Assembly buffer is empty.";
                errorCode = "empty_buffer";
                return false;
            }

            try
            {
                string? problem = AgentBuildSeed.CompatibilityProblem(buf, requireContract: false, out string? simpleName);
                if (problem is not null)
                {
                    this.logger.Debug($"Rejected incompatible assembly: {problem}");
                    error = problem;
                    errorCode = "incompatible_assembly";
                    return false;
                }

                if (IsContractAssembly(simpleName))
                {
                    error = $"Cannot load contract assembly '{simpleName}' into the plugin load context.";
                    errorCode = "incompatible_assembly";
                    this.logger.Debug(error);
                    return false;
                }

                lock (this.loadLock)
                {
                    if (!string.IsNullOrEmpty(simpleName) && TryFindLoadedAssembly(simpleName, out _))
                    {
                        return true;
                    }

                    LoadAssemblyFromBytes(buf);
                    return true;
                }
            }
            catch (Exception e)
            {
                this.logger.Debug($"Failed to load assembly: {e}");
                error = e.Message;
                errorCode = "load_error";
                return false;
            }
        }

        /// <inheritdoc />
        public bool LoadAssembly(byte[] buf) => LoadAssembly(buf, out _, out _);

        /// <summary>
        /// Loads and registers one or more <see cref="IPlugin"/> implementations from <paramref name="buf"/>.
        /// </summary>
        public bool LoadPlugin(string pluginName, byte[] buf, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(pluginName) || buf is not { Length: > 0 })
            {
                error = $"Invalid plugin load request for '{pluginName}'.";
                this.logger.Debug(error);
                return false;
            }

            lock (this.loadLock)
            {
                if (IsPluginRegisteredOrBaked(pluginName))
                {
                    error = "Plugin already loaded.";
                    this.logger.Debug($"Plugin '{pluginName}' is already loaded.");
                    return false;
                }

                try
                {
                    string? problem = AgentBuildSeed.CompatibilityProblem(buf, requireContract: true, out string? simpleName);
                    if (problem is not null)
                    {
                        this.logger.Debug($"Rejected incompatible assembly: {problem}");
                        error = problem;
                        return false;
                    }

                    if (IsContractAssembly(simpleName))
                    {
                        error = $"Cannot load contract assembly '{simpleName}' as a plugin.";
                        this.logger.Debug(error);
                        return false;
                    }

                    Assembly loadedAssembly = !string.IsNullOrEmpty(simpleName) && TryFindLoadedAssembly(simpleName, out Assembly? existing)
                        ? existing
                        : LoadAssemblyFromBytes(buf);

                    if (ParseAssemblyForPlugins(loadedAssembly, pluginName, out error))
                    {
                        return true;
                    }

                    error ??= $"No valid plugin implementation found in assembly for '{pluginName}'.";
                    return false;
                }
                catch (Exception e)
                {
                    this.logger.Debug($"Failed to load plugin '{pluginName}': {e}");
                    error = e.Message;
                    return false;
                }
            }
        }

        /// <inheritdoc />
        public bool LoadPlugin(string pluginName, byte[] buf) => LoadPlugin(pluginName, buf, out _);

        /// <summary>
        /// Looks up a loaded or baked-in plugin by command name and casts it to <typeparamref name="T"/>.
        /// </summary>
        public bool TryGetPlugin<T>(string name, [NotNullWhen(true)] out T? plugin) where T : IPlugin
        {
            plugin = default;
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            if (!this.loadedPlugins.TryGetValue(name, out IPlugin? plug) && !TryLoadPlugin(name, out plug))
            {
                return false;
            }

            if (plug is not T typedPlugin)
            {
                return false;
            }

            plugin = typedPlugin;
            return true;
        }

        /// <summary>
        /// Searches assemblies dynamically loaded into the plugin <see cref="AssemblyLoadContext"/> for a concrete
        /// implementation of <typeparamref name="T"/> with a public parameterless constructor.
        /// </summary>
        public T? TryCreateLoadedService<T>() where T : class
        {
            Assembly[] assemblies;
            lock (this.loadLock)
            {
                assemblies = this.loadContext.Assemblies.ToArray();
            }

            foreach (Assembly asm in assemblies)
            {
                T? service = TryCreateServiceFromAssembly<T>(asm);
                if (service is not null)
                {
                    return service;
                }
            }

            return null;
        }

        private bool TryLoadPlugin(string name, out IPlugin? plugOut)
        {
            lock (this.loadLock)
            {
                if (this.loadedPlugins.TryGetValue(name, out plugOut))
                {
                    return true;
                }

                if (this.bakedPluginFactories is not null)
                {
                    return TryCreateBakedPlugin(this.bakedPluginFactories, name, out plugOut);
                }

                return TryLoadPluginFromDiskFallback(name, out plugOut);
            }
        }

        private bool TryCreateBakedPlugin(
            IReadOnlyDictionary<string, PluginFactory> factories,
            string name,
            out IPlugin? plugOut)
        {
            plugOut = null;
            if (!factories.TryGetValue(name, out PluginFactory? factory))
            {
                return false;
            }

            try
            {
                IPlugin created = factory(this.messageManager, this.agentConfig, this.logger, this.tokenManager, this.spawner, this.pythonManager);
                plugOut = RegisterPlugin(created, name);
                return true;
            }
            catch (Exception e)
            {
                this.logger.Debug($"Failed to create baked-in plugin '{name}': {e.Message}");
                return false;
            }
        }

        private bool TryLoadPluginFromDiskFallback(string name, out IPlugin? plugOut)
        {
            plugOut = null;
            try
            {
                string assemblyName = AgentBuildInfo.CommandAssemblies.GetValueOrDefault(name, name);
                Assembly tasksAsm = Assembly.Load(new AssemblyName(assemblyName));
                if (ParseAssemblyForPlugins(tasksAsm, name, out _))
                {
                    return this.loadedPlugins.TryGetValue(name, out plugOut);
                }
            }
            catch (Exception e)
            {
                this.logger.Debug($"Failed to load plugin assembly '{name}': {e.Message}");
            }

            return false;
        }

        private T? TryCreateServiceFromAssembly<T>(Assembly asm) where T : class
        {
            foreach (Type t in GetLoadableTypes(asm, out _))
            {
                if (!IsConcreteAssignableType(t, typeof(T)) || t.GetConstructor(Type.EmptyTypes) is null)
                {
                    continue;
                }

                try
                {
                    return (T)Activator.CreateInstance(t)!;
                }
                catch (Exception e)
                {
                    this.logger.Debug($"Failed to create service '{t.FullName}': {UnwrapException(e).Message}");
                }
            }

            return null;
        }

        private bool ParseAssemblyForPlugins(Assembly asm, string requestedName, out string? error)
        {
            error = null;
            IEnumerable<Type> types = GetLoadableTypes(asm, out Exception? firstLoaderError);

            IPlugin? firstRegistered = null;
            bool matchedRequested = false;
            string? firstActivationError = null;

            foreach (Type t in types)
            {
                if (!IsConcreteAssignableType(t, typeof(IPlugin)) || t.GetConstructor(PluginConstructorSignature) is null)
                {
                    continue;
                }

                if (!TryInstantiatePlugin(t, out IPlugin? plug, out string? activationError))
                {
                    firstActivationError ??= activationError;
                    continue;
                }

                IPlugin registered = this.loadedPlugins.GetOrAdd(plug.Name, plug);
                firstRegistered ??= registered;
                if (string.Equals(registered.Name, requestedName, StringComparison.Ordinal))
                {
                    matchedRequested = true;
                }
            }

            if (firstRegistered is not null)
            {
                if (!matchedRequested)
                {
                    this.loadedPlugins.TryAdd(requestedName, firstRegistered);
                }

                return true;
            }

            error = firstActivationError
                ?? (firstLoaderError is not null
                    ? $"Failed to load types for plugin '{requestedName}': {firstLoaderError.Message}"
                    : null);
            return false;
        }

        private bool TryInstantiatePlugin(Type type, [NotNullWhen(true)] out IPlugin? plugin, out string? error)
        {
            plugin = null;
            error = null;
            try
            {
                var created = (IPlugin)Activator.CreateInstance(
                    type,
                    this.messageManager,
                    this.agentConfig,
                    this.logger,
                    this.tokenManager,
                    this.spawner,
                    this.pythonManager)!;

                if (string.IsNullOrWhiteSpace(created.Name))
                {
                    error = $"Plugin type '{type.FullName}' returned an empty Name.";
                    this.logger.Debug(error);
                    return false;
                }

                plugin = created;
                return true;
            }
            catch (Exception e)
            {
                Exception root = UnwrapException(e);
                error = root.Message;
                this.logger.Debug($"Failed to instantiate plugin '{type.FullName}': {root}");
                return false;
            }
        }

        private IPlugin RegisterPlugin(IPlugin plugin, string requestedName)
        {
            IPlugin registered = this.loadedPlugins.GetOrAdd(requestedName, plugin);
            if (!string.Equals(registered.Name, requestedName, StringComparison.Ordinal))
            {
                this.loadedPlugins.TryAdd(registered.Name, registered);
            }

            return registered;
        }

        private bool IsPluginRegisteredOrBaked(string pluginName)
        {
            return this.loadedPlugins.ContainsKey(pluginName)
                || (this.bakedPluginFactories is not null && this.bakedPluginFactories.ContainsKey(pluginName));
        }

        private bool TryFindLoadedAssembly(string simpleName, [NotNullWhen(true)] out Assembly? assembly)
        {
            foreach (Assembly asm in this.loadContext.Assemblies)
            {
                if (string.Equals(asm.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                {
                    assembly = asm;
                    return true;
                }
            }

            assembly = null;
            return false;
        }

        private Assembly LoadAssemblyFromBytes(byte[] buf)
        {
            using var ms = new MemoryStream(buf, writable: false);
            return this.loadContext.LoadFromStream(ms);
        }

        private IEnumerable<Type> GetLoadableTypes(Assembly asm, out Exception? firstLoaderError)
        {
            try
            {
                firstLoaderError = null;
                return asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                firstLoaderError = null;
                string? asmName = asm.GetName().Name;
                foreach (Exception? loaderEx in ex.LoaderExceptions)
                {
                    if (loaderEx is not null)
                    {
                        firstLoaderError ??= loaderEx;
                        this.logger.Debug($"Loader exception inspecting '{asmName}': {loaderEx.Message}");
                    }
                }

                return ex.Types.Where(t => t is not null).Cast<Type>();
            }
        }

        private static bool IsConcreteAssignableType(Type candidate, Type targetType)
        {
            return candidate.IsClass
                && !candidate.IsAbstract
                && !candidate.ContainsGenericParameters
                && targetType.IsAssignableFrom(candidate);
        }

        private static bool IsContractAssembly(string? simpleName) =>
            string.Equals(simpleName, ContractAssemblyName, StringComparison.OrdinalIgnoreCase);

        private static Exception UnwrapException(Exception ex) =>
            ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException : ex;
    }
}
