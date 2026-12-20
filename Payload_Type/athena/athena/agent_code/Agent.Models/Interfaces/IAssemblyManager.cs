using System.Diagnostics.CodeAnalysis;
using Agent.Models;

namespace Agent.Interfaces
{
    public delegate IPlugin PluginFactory(
        IMessageManager messageManager,
        IAgentConfig agentConfig,
        ILogger logger,
        ITokenManager tokenManager,
        ISpawner spawner,
        IPythonManager pythonManager);

    public interface IAssemblyManager
    {
        bool LoadAssembly(byte[] buf, out string? error, out string? errorCode);

        bool LoadAssembly(byte[] buf) => LoadAssembly(buf, out _, out _);

        bool LoadPlugin(string pluginName, byte[] buf, out string? error);

        bool LoadPlugin(string pluginName, byte[] buf) => LoadPlugin(pluginName, buf, out _);

        bool TryGetPlugin<T>(string name, [NotNullWhen(true)] out T? plugin) where T : IPlugin;
    }
}
