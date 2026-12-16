using System.Reflection;
using Agent.Interfaces;
using Agent.Managers;

namespace Agent.Tests
{
    public sealed class PluginLoader
    {
        public IMessageManager messageManager { get; set; }
        public IAgentConfig agentConfig { get; set; } = new TestAgentConfig();
        public ILogger logger { get; set; } = new TestLogger();
        public ITokenManager tokenManager { get; set; } = new TestTokenManager();
        public ISpawner spawner { get; set; } = new TestSpawner();
        public IPythonManager pyManager { get; set; }

        public PluginLoader(IMessageManager messageManager, IAgentConfig? agentConfig = null, IPythonManager? pyManager = null)
        {
            this.messageManager = messageManager;
            if (agentConfig is not null)
            {
                this.agentConfig = agentConfig;
            }

            this.pyManager = pyManager ?? new PythonManager();
        }

        public IPlugin? LoadPluginFromDisk(string pluginName)
        {
            Assembly pluginAsm = Assembly.Load($"{pluginName}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            foreach (Type type in pluginAsm.GetTypes())
            {
                if (!type.IsAbstract && typeof(IPlugin).IsAssignableFrom(type))
                {
                    return (IPlugin?)Activator.CreateInstance(type, messageManager, agentConfig, logger, tokenManager, spawner, pyManager);
                }
            }

            return null;
        }
    }
}
