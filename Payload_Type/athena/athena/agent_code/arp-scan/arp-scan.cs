using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class ArpEntryOutput
    {
        [JsonPropertyName("ip")]
        public string Ip { get; set; } = string.Empty;

        [JsonPropertyName("mac")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Mac { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ArpEntryOutput))]
    internal partial class ArpJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int MacAddressByteLength = 6;
        private const string EmptyMacAddress = "00-00-00-00-00-00";

        public string Name => "arp-scan";
        private IMessageManager messageManager { get; set; }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(int DestIP, int SrcIP, byte[] pMacAddr, ref uint PhyAddrLen);

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public async Task Execute(ServerJob job)
        {
            IPNetwork ipnetwork;
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (!args.TryGetValue("cidr", out var cidr) || !IPNetwork.TryParse(cidr, out var parsedNetwork) || parsedNetwork is null)
                {
                    messageManager.WriteError(job.task.id, "Invalid or missing CIDR parameter.", "invalid_cidr");
                    return;
                }

                if (args.TryGetValue("timeout", out var timeoutStr) &&
                    !string.IsNullOrWhiteSpace(timeoutStr) &&
                    !int.TryParse(timeoutStr, out _))
                {
                    messageManager.WriteError(job.task.id, "Invalid timeout parameter.", "invalid_timeout");
                    return;
                }

                ipnetwork = parsedNetwork;
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.Message, "arp_error");
                return;
            }

            try
            {
                System.Net.IPAddressCollection iac = ipnetwork.ListIPAddress();
                await CheckStatusAsync(iac, job.task.id);
                messageManager.WriteComplete(job.task.id);
            }
            catch (Exception e)
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new ErrorOutput { Error = e.ToString(), Code = "arp_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: true,
                    status: "error");
            }
        }

        private static string MacAddresstoString(byte[] macAdrr)
        {
            string macString = BitConverter.ToString(macAdrr);
            return macString.ToUpper();
        }

        private ArpEntryOutput? ThreadedARPRequest(string ipString)
        {
            byte[] macAddr = new byte[MacAddressByteLength];
            uint macAddrLen = MacAddressByteLength;

            try
            {
                if (!IPAddress.TryParse(ipString, out IPAddress? ipAddress))
                {
                    return new ArpEntryOutput
                    {
                        Ip = ipString,
                        Status = "invalid",
                        Error = "Invalid IP address",
                    };
                }

                int result = SendARP(BitConverter.ToInt32(ipAddress.GetAddressBytes(), 0), 0, macAddr, ref macAddrLen);
                if (result == 0)
                {
                    string macString = MacAddresstoString(macAddr);
                    if (macString != EmptyMacAddress)
                    {
                        return new ArpEntryOutput
                        {
                            Ip = ipString,
                            Mac = macString,
                            Status = "alive",
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                return new ArpEntryOutput
                {
                    Ip = ipString,
                    Status = "invalid",
                    Error = ex.Message,
                };
            }

            return null;
        }

        private Task CheckStatusAsync(System.Net.IPAddressCollection ipList, string task_id)
        {
            return Task.Run(() =>
            {
                Parallel.ForEach(ipList, ipAddress =>
                {
                    ArpEntryOutput? entry = ThreadedARPRequest(ipAddress.ToString());
                    if (entry is not null)
                    {
                        messageManager.WriteNdJson(task_id, entry, ArpJsonContext.Default.ArpEntryOutput);
                    }
                });
            });
        }
    }
}
