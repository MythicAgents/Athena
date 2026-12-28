using System.Net.Sockets;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class TestPortResultOutput
    {
        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        public int Port { get; set; }

        [JsonPropertyName("open")]
        public bool Open { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(TestPortResultOutput))]
    internal partial class TestPortJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int ConnectTimeoutMs = 3000;
        private const int MinPort = 1;
        private const int MaxPort = 65535;

        public string Name => "test-port";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public async Task Execute(ServerJob job)
        {
            string[] hosts;
            string[] ports;
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);

                if (args.TryGetValue("targetlist", out var targetList))
                {
                    if (string.IsNullOrWhiteSpace(targetList))
                    {
                        messageManager.WriteError(job.task.id, "A file was provided but contained no data", "empty_targetlist");
                        return;
                    }

                    hosts = GetTargetsFromFile(Convert.FromBase64String(targetList))
                        .Where(h => !string.IsNullOrWhiteSpace(h))
                        .ToArray();
                }
                else if (args.TryGetValue("hosts", out var hostsArg) && !string.IsNullOrWhiteSpace(hostsArg))
                {
                    hosts = hostsArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
                }
                else
                {
                    messageManager.WriteError(job.task.id, "No targets provided!", "missing_targets");
                    return;
                }

                if (hosts.Length < 1)
                {
                    messageManager.WriteError(job.task.id, "No targets provided!", "missing_targets");
                    return;
                }

                if (!args.TryGetValue("ports", out var portsArg) || string.IsNullOrWhiteSpace(portsArg))
                {
                    messageManager.WriteError(job.task.id, "No ports provided!", "missing_ports");
                    return;
                }

                ports = portsArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.Message, "test_port_error");
                return;
            }

            try
            {
                CancellationToken jobToken = job.cancellationtokensource?.Token ?? CancellationToken.None;
                string[] cleanedHosts = hosts.Select(h => h.Trim()).Where(h => !string.IsNullOrEmpty(h)).ToArray();
                string[] cleanedPorts = ports.Select(p => p.Trim()).Where(p => !string.IsNullOrEmpty(p)).ToArray();

                await Parallel.ForEachAsync(cleanedHosts, jobToken, async (host, ct) =>
                {
                    foreach (var portStr in cleanedPorts)
                    {
                        TestPortResultOutput result = await CheckPortAsync(host, portStr, ct);
                        messageManager.WriteNdJson(job.task.id, result, TestPortJsonContext.Default.TestPortResultOutput);
                    }
                });

                messageManager.WriteComplete(job.task.id, BuildPortScanEvents(cleanedHosts, cleanedPorts));
            }
            catch (Exception e)
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new ErrorOutput { Error = e.ToString(), Code = "test_port_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: true,
                    status: "error");
            }
        }

        private static Dictionary<string, string>? BuildPortScanEvents(string[] hosts, string[] ports)
        {
            if (hosts.Length == 0 || ports.Length == 0)
            {
                return null;
            }

            const int MaxInlinePorts = 10;
            string portSummary = ports.Length <= MaxInlinePorts
                ? string.Join(",", ports)
                : $"{ports.Length} ports ({MessageManagerExtensions.FormatItemPreview(ports, separator: ",")})";

            if (hosts.Length == 1)
            {
                return MessageManagerExtensions.CreateEventMap("nc", $"TCP port scan {hosts[0]} ({portSummary})", hosts[0]);
            }

            string hostPreview = MessageManagerExtensions.FormatItemPreview(hosts);
            return MessageManagerExtensions.CreateEventMap("nc", $"TCP port scan {hosts.Length} hosts ({hostPreview}) ({portSummary})");
        }

        private static async Task<TestPortResultOutput> CheckPortAsync(string host, string portStr, CancellationToken ct)
        {
            if (!int.TryParse(portStr, out int portNum) || portNum < MinPort || portNum > MaxPort)
            {
                return new TestPortResultOutput
                {
                    Host = host,
                    Port = portNum,
                    Open = false,
                    Error = $"Invalid port: {portStr}",
                };
            }

            try
            {
                using var tcpClient = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(ConnectTimeoutMs);

                await tcpClient.ConnectAsync(host, portNum, cts.Token);
                return new TestPortResultOutput
                {
                    Host = host,
                    Port = portNum,
                    Open = tcpClient.Connected,
                    Error = null,
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new TestPortResultOutput
                {
                    Host = host,
                    Port = portNum,
                    Open = false,
                    Error = "Timeout",
                };
            }
            catch (Exception e)
            {
                return new TestPortResultOutput
                {
                    Host = host,
                    Port = portNum,
                    Open = false,
                    Error = e.Message,
                };
            }
        }

        private static IEnumerable<string> GetTargetsFromFile(byte[] b)
        {
            string allData = Misc.GetEncoding(b).GetString(b);
            return allData.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        }
    }
}

