using Agent.Interfaces;
using Agent.Models;

namespace Agent.Config
{
    internal delegate IPlugin BakedPluginFactory(
        IMessageManager messageManager,
        IAgentConfig config,
        ILogger logger,
        ITokenManager tokenManager,
        ISpawner spawner,
        IPythonManager pythonManager);

    /// <summary>
    /// Factories for profiles and command plugins compiled directly into the payload.
    /// Overwritten by builder.py during Mythic builds so baked-in modules are wired
    /// statically without reflection or TrimmerRootAssembly directives.
    /// </summary>
    internal static class BakedModules
    {
        internal static bool HasGeneratedRegistry => false;

        internal static IReadOnlyList<IProfile> CreateProfiles(
            IAgentConfig config,
            ICryptoManager crypto,
            ILogger logger,
            IMessageManager messageManager)
            => Array.Empty<IProfile>();

        internal static IReadOnlyDictionary<string, Func<IMessageManager, IAgentConfig, ILogger, ITokenManager, ISpawner, IPythonManager, IPlugin>>
            CreatePluginFactories()
            => new Dictionary<string, Func<IMessageManager, IAgentConfig, ILogger, ITokenManager, ISpawner, IPythonManager, IPlugin>>();
    }
}
