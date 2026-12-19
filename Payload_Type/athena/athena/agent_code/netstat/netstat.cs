using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class NetstatConnectionOutput
    {
        [JsonPropertyName("protocol")]
        public string Protocol { get; set; } = string.Empty;

        [JsonPropertyName("local_address")]
        public string LocalAddress { get; set; } = string.Empty;

        [JsonPropertyName("local_port")]
        public int LocalPort { get; set; }

        [JsonPropertyName("remote_address")]
        public string RemoteAddress { get; set; } = string.Empty;

        [JsonPropertyName("remote_port")]
        public int RemotePort { get; set; }

        [JsonPropertyName("state")]
        public string State { get; set; } = string.Empty;

        [JsonPropertyName("pid")]
        public int Pid { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<NetstatConnectionOutput>))]
    internal partial class NetstatJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "netstat";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            if (!OperatingSystem.IsWindows())
            {
                _messageManager.WriteError(job.task.id, "netstat is only supported on Windows.", "unsupported_platform");
                return Task.CompletedTask;
            }

            try
            {
                var connections = new List<NetstatConnectionOutput>();
                foreach (TcpRow tcpRow in ManagedIpHelper.GetExtendedTcpTable(true))
                {
                    connections.Add(new NetstatConnectionOutput
                    {
                        Protocol = "TCP",
                        LocalAddress = tcpRow.LocalEndPoint.Address.ToString(),
                        LocalPort = tcpRow.LocalEndPoint.Port,
                        RemoteAddress = tcpRow.RemoteEndPoint.Address.ToString(),
                        RemotePort = tcpRow.RemoteEndPoint.Port,
                        State = tcpRow.State.ToString(),
                        Pid = tcpRow.ProcessId,
                    });
                }

                _messageManager.WriteJson(
                    job.task.id,
                    connections,
                    NetstatJsonContext.Default.ListNetstatConnectionOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "netstat_error");
            }

            return Task.CompletedTask;
        }
    }
}
