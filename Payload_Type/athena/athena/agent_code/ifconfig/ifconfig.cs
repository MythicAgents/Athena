using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class NetworkInterfaceOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("mac_address")]
        public string MacAddress { get; set; } = string.Empty;

        [JsonPropertyName("ipv4_addresses")]
        public List<string> Ipv4Addresses { get; set; } = new();

        [JsonPropertyName("ipv6_addresses")]
        public List<string> Ipv6Addresses { get; set; } = new();

        [JsonPropertyName("subnet_masks")]
        public List<string> SubnetMasks { get; set; } = new();

        [JsonPropertyName("gateways")]
        public List<string> Gateways { get; set; } = new();

        [JsonPropertyName("dns_servers")]
        public List<string> DnsServers { get; set; } = new();
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<NetworkInterfaceOutput>))]
    internal partial class IfconfigJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "ifconfig";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
                var output = new List<NetworkInterfaceOutput>(interfaces.Length);

                foreach (NetworkInterface netInterface in interfaces)
                {
                    output.Add(MapInterface(netInterface));
                }

                _messageManager.WriteJson(
                    job.task.id,
                    output,
                    IfconfigJsonContext.Default.ListNetworkInterfaceOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "ifconfig_error");
            }

            return Task.CompletedTask;
        }

        private static NetworkInterfaceOutput MapInterface(NetworkInterface netInterface)
        {
            byte[]? macBytes = netInterface.GetPhysicalAddress()?.GetAddressBytes();
            string macAddress = macBytes is { Length: > 0 }
                ? string.Join(":", macBytes.Select(b => b.ToString("X2")))
                : string.Empty;

            var item = new NetworkInterfaceOutput
            {
                Name = netInterface.Name ?? string.Empty,
                Description = netInterface.Description ?? string.Empty,
                Type = netInterface.NetworkInterfaceType.ToString(),
                Status = netInterface.OperationalStatus.ToString(),
                MacAddress = macAddress,
            };

            PopulateIpProperties(netInterface, item);
            return item;
        }

        private static void PopulateIpProperties(NetworkInterface netInterface, NetworkInterfaceOutput item)
        {
            IPInterfaceProperties ipProps;
            try
            {
                ipProps = netInterface.GetIPProperties();
            }
            catch
            {
                return;
            }

            foreach (UnicastIPAddressInformation unicast in ipProps.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    item.Ipv4Addresses.Add(unicast.Address.ToString());
                    if (unicast.IPv4Mask is not null)
                    {
                        item.SubnetMasks.Add(unicast.IPv4Mask.ToString());
                    }
                }
                else if (unicast.Address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    item.Ipv6Addresses.Add(unicast.Address.ToString());
                }
            }

            foreach (GatewayIPAddressInformation gateway in ipProps.GatewayAddresses)
            {
                if (gateway?.Address is not null)
                {
                    item.Gateways.Add(gateway.Address.ToString());
                }
            }

            foreach (var dns in ipProps.DnsAddresses)
            {
                if (dns is not null)
                {
                    item.DnsServers.Add(dns.ToString());
                }
            }
        }
    }
}
