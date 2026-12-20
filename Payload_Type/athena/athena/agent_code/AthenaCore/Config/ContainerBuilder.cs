using Agent.Crypto;
using Agent.Interfaces;
using Agent.Managers;
using Agent.Models;
using Agent.Utilities;
using System.Reflection;

namespace Agent.Config
{
    public static class ContainerBuilder
    {
        public static IAgent Build()
        {
            ILogger logger = new LogManager();
            IAgentConfig agentConfig = new AgentConfig();
            IMessageManager messageManager = new MessageManager(logger);
            ISpawner spawner = new ProcessSpawner(messageManager, logger);
            ICryptoManager crypto = new AgentCrypto(agentConfig, logger);
#pragma warning disable CA1416 // AthenaCore.csproj binds TokenManager to the target OS manager assembly.
            ITokenManager tokenManager = new TokenManager(logger);
#pragma warning restore CA1416

            IReadOnlyDictionary<string, PluginFactory>? bakedPluginFactories = BakedModules.HasGeneratedRegistry
                ? BakedModules.CreatePluginFactories()
                : null;

#if INCLUDE_PYTHON
            IPythonManager pythonManager = new PythonManager();
            var assemblyManager = new AssemblyManager(
                messageManager,
                logger,
                agentConfig,
                tokenManager,
                spawner,
                pythonManager,
                bakedPluginFactories);
#else
            var lazyPython = new LazyPythonManager();
            var assemblyManager = new AssemblyManager(
                messageManager,
                logger,
                agentConfig,
                tokenManager,
                spawner,
                lazyPython,
                bakedPluginFactories);
            lazyPython.SetResolver(() => assemblyManager.TryCreateLoadedService<IPythonManager>());
#endif

            ITaskManager taskManager = new TaskManager(logger, assemblyManager, messageManager, tokenManager);
            IReadOnlyList<IProfile> profiles = LoadProfiles(agentConfig, crypto, logger, messageManager);

            return new AthenaCore(profiles, taskManager, logger, agentConfig, tokenManager, Array.Empty<IAgentMod>());
        }

        private static IReadOnlyList<IProfile> LoadProfiles(
            IAgentConfig config,
            ICryptoManager crypto,
            ILogger logger,
            IMessageManager messageManager)
        {
            if (BakedModules.HasGeneratedRegistry)
            {
                return BakedModules.CreateProfiles(config, crypto, logger, messageManager);
            }

            var profiles = new List<IProfile>();
            foreach (var profile in AgentBuildInfo.ProfileAssemblies)
            {
                try
                {
                    Assembly profileAsm = Assembly.Load($"{profile.Value}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
                    foreach (Type type in profileAsm.GetTypes())
                    {
                        if (!type.IsClass || type.IsAbstract || !typeof(IProfile).IsAssignableFrom(type))
                        {
                            continue;
                        }

                        if (Activator.CreateInstance(type, config, crypto, logger, messageManager) is IProfile instance)
                        {
                            profiles.Add(instance);
                        }
                    }
                }
                catch
                {
                }
            }

            return profiles;
        }
    }
}
