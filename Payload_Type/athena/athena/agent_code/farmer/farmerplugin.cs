using System.Security.Cryptography.X509Certificates;
using Agent.Capture;
using Agent.Interfaces;
using Agent.Models;
using farmer;

namespace Agent
{
    public class Plugin : CapturePlugin
    {
        public override string Name => "farmer";

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : base(messageManager, config, logger, tokenManager, spawner, pythonManager)
        {
        }

        protected override CaptureListener CreateListener(string parameters, string task_id, Action onStopped)
        {
            FarmerArgs args = WireJson.Deserialize<FarmerArgs>(parameters)
                ?? throw new ArgumentException("Invalid parameters.");
            var certificate = args.ssl ? CaptureCertificate.Load(args.thumbprint) : null;
            bool basicAuth = string.Equals(args.auth, "basic", StringComparison.OrdinalIgnoreCase);
            var server = new FarmerServer(this.logger, this.messageManager, task_id, onStopped, certificate, basicAuth);
            server.Initialize(args.port);
            return server;
        }
    }
}
