using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Agent.Profiles
{
    internal interface IDnsTransport : IDisposable
    {
        Task<DnsWireResponse?> ExchangeAsync(string fqdn, DnsRecordType qType, CancellationToken ct);
    }

    internal sealed class SocketDnsTransport : IDnsTransport
    {
        private const int DefaultDnsPort = 53;
        private const int ExchangeTimeoutMs = 5_000;
        private const ushort EdnsPayloadSize = 4096;
        private const string FallbackDnsServer = "8.8.8.8:53";

        private readonly string _serverSpec;
        private IPEndPoint? _cachedEndpoint;

        public SocketDnsTransport(string? dnsServer)
        {
            _serverSpec = string.IsNullOrWhiteSpace(dnsServer) ? DiscoverSystemDnsServer() : dnsServer.Trim();
        }

        public async Task<DnsWireResponse?> ExchangeAsync(string fqdn, DnsRecordType qType, CancellationToken ct)
        {
            IPEndPoint? endpoint = await ResolveEndpointAsync(ct).ConfigureAwait(false);
            if (endpoint is null)
            {
                return null;
            }

            ushort txId = GenerateTransactionId();
            byte[] query = DnsWireCodec.BuildQuery(txId, fqdn, qType, EdnsPayloadSize);

            DnsWireResponse? udpResp = await ExchangeUdpAsync(endpoint, query, txId, ct).ConfigureAwait(false);
            if (udpResp is null)
            {
                return null;
            }

            if (!udpResp.Truncated)
            {
                return udpResp;
            }

            return await ExchangeTcpAsync(endpoint, query, txId, ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
        }

        internal static (string Host, int Port) ParseServerSpec(string serverSpec)
        {
            string trimmed = serverSpec.Trim();
            if (trimmed.StartsWith('[') && trimmed.Contains(']'))
            {
                int closing = trimmed.IndexOf(']');
                string host = trimmed[1..closing];
                string remainder = trimmed[(closing + 1)..];
                if (remainder.StartsWith(':') && int.TryParse(remainder[1..], out int v6Port) && IsValidPort(v6Port))
                {
                    return (host, v6Port);
                }

                return (host, DefaultDnsPort);
            }

            int lastColon = trimmed.LastIndexOf(':');
            if (lastColon > 0 && trimmed.IndexOf(':') == lastColon &&
                int.TryParse(trimmed[(lastColon + 1)..], out int port) && IsValidPort(port))
            {
                return (trimmed[..lastColon], port);
            }

            return (trimmed, DefaultDnsPort);
        }

        private async Task<DnsWireResponse?> ExchangeUdpAsync(
            IPEndPoint endpoint,
            byte[] query,
            ushort expectedTxId,
            CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ExchangeTimeoutMs);

            using var udp = new UdpClient(endpoint.AddressFamily);
            try
            {
                await udp.SendAsync(query, endpoint, timeoutCts.Token).ConfigureAwait(false);
                while (!timeoutCts.IsCancellationRequested)
                {
                    UdpReceiveResult received = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                    if (!received.RemoteEndPoint.Equals(endpoint))
                    {
                        continue;
                    }

                    if (!DnsWireCodec.TryParseResponse(received.Buffer, out DnsWireResponse? parsed) ||
                        parsed is null || parsed.TransactionId != expectedTxId)
                    {
                        continue;
                    }

                    return parsed;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        private async Task<DnsWireResponse?> ExchangeTcpAsync(
            IPEndPoint endpoint,
            byte[] query,
            ushort expectedTxId,
            CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ExchangeTimeoutMs);

            using var tcp = new TcpClient(endpoint.AddressFamily);
            try
            {
                await tcp.ConnectAsync(endpoint, timeoutCts.Token).ConfigureAwait(false);
                using NetworkStream stream = tcp.GetStream();

                byte[] lenPrefix = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(lenPrefix, (ushort)query.Length);
                await stream.WriteAsync(lenPrefix, timeoutCts.Token).ConfigureAwait(false);
                await stream.WriteAsync(query, timeoutCts.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

                await stream.ReadExactlyAsync(lenPrefix, timeoutCts.Token).ConfigureAwait(false);
                int responseLen = BinaryPrimitives.ReadUInt16BigEndian(lenPrefix);
                if (responseLen == 0)
                {
                    return null;
                }

                byte[] responseBytes = new byte[responseLen];
                await stream.ReadExactlyAsync(responseBytes, timeoutCts.Token).ConfigureAwait(false);

                if (!DnsWireCodec.TryParseResponse(responseBytes, out DnsWireResponse? parsed) ||
                    parsed is null || parsed.TransactionId != expectedTxId)
                {
                    return null;
                }

                return parsed;
            }
            catch
            {
                return null;
            }
        }

        private async Task<IPEndPoint?> ResolveEndpointAsync(CancellationToken ct)
        {
            if (_cachedEndpoint is not null)
            {
                return _cachedEndpoint;
            }

            (string host, int port) = ParseServerSpec(_serverSpec);
            if (IPAddress.TryParse(host, out IPAddress? ip))
            {
                _cachedEndpoint = new IPEndPoint(ip, port);
                return _cachedEndpoint;
            }

            try
            {
                IPAddress[] resolved = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                if (resolved.Length == 0)
                {
                    return null;
                }

                _cachedEndpoint = new IPEndPoint(resolved[0], port);
                return _cachedEndpoint;
            }
            catch
            {
                return null;
            }
        }

        private static string DiscoverSystemDnsServer()
        {
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                    {
                        continue;
                    }

                    IPAddress? dnsAddr = nic.GetIPProperties().DnsAddresses
                        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (dnsAddr is not null)
                    {
                        return $"{dnsAddr}:{DefaultDnsPort}";
                    }
                }
            }
            catch
            {
            }

            return FallbackDnsServer;
        }

        private static ushort GenerateTransactionId()
        {
            Span<byte> bytes = stackalloc byte[2];
            RandomNumberGenerator.Fill(bytes);
            ushort id = BinaryPrimitives.ReadUInt16BigEndian(bytes);
            return id == 0 ? (ushort)1 : id;
        }

        private static bool IsValidPort(int port) => port is >= 1 and <= 65535;
    }
}
