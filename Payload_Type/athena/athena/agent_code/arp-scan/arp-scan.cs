using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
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
        private const int DefaultTimeoutSeconds = 60;
        private const int MaxConcurrentProbes = 64;
        private const int MacBufferLength = 8;
        private const int Ipv4ByteLength = 4;

        private readonly record struct ArpScanRequest(string Cidr, Ipv4CidrRange Range, int TimeoutSeconds);

        public string Name => "arp-scan";
        private readonly IMessageManager _messageManager;
        private readonly Func<IPAddress, CancellationToken, ArpEntryOutput?> _arpProbe;
        private readonly bool _usesNativeSendArp;

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint SendARP(uint destIp, uint srcIp, byte[] pMacAddr, ref uint phyAddrLen);

        public Plugin(
            IMessageManager messageManager,
            IAgentConfig config,
            ILogger logger,
            ITokenManager tokenManager,
            ISpawner spawner,
            IPythonManager pythonManager)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            _messageManager = messageManager;
            _arpProbe = ProbeNativeArp;
            _usesNativeSendArp = true;
        }

        internal Plugin(IMessageManager messageManager, Func<IPAddress, CancellationToken, ArpEntryOutput?> arpProbe)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(arpProbe);
            _messageManager = messageManager;
            _arpProbe = arpProbe;
            _usesNativeSendArp = false;
        }

        public async Task Execute(ServerJob job)
        {
            ArgumentNullException.ThrowIfNull(job);

            if (_usesNativeSendArp && !OperatingSystem.IsWindows())
            {
                _messageManager.WriteError(job.task.id, "arp-scan is only supported on Windows.", "unsupported_os");
                return;
            }

            (ArpScanRequest? request, string? error, string? errorCode) = ParseRequest(job.task.parameters);
            if (request is null)
            {
                _messageManager.WriteError(job.task.id, error!, errorCode!);
                return;
            }

            CancellationToken jobToken = job.cancellationtokensource?.Token ?? CancellationToken.None;
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(request.Value.TimeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(jobToken, timeoutCts.Token);

            await ExecuteScanAsync(request.Value.Cidr, request.Value.Range, job.task.id, linkedCts.Token);
        }

        private async Task ExecuteScanAsync(string cidr, Ipv4CidrRange range, string taskId, CancellationToken cancellationToken)
        {
            Dictionary<string, string> scanEvent = MessageManagerExtensions.CreateEventMap("nc", $"ARP scan {cidr}");
            try
            {
                await ScanRangeAsync(range, taskId, cancellationToken);
                _messageManager.WriteComplete(taskId, scanEvent);
            }
            catch (OperationCanceledException)
            {
                _messageManager.WriteComplete(taskId, scanEvent);
            }
            catch (Exception e)
            {
                _messageManager.WriteNdJson(
                    taskId,
                    new ErrorOutput { Error = e.ToString(), Code = "arp_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: true,
                    status: "error");
            }
        }

        private static (ArpScanRequest? Request, string? Error, string? ErrorCode) ParseRequest(string parameters)
        {
            Dictionary<string, string> args = Misc.ConvertJsonStringToDict(parameters);
            if (!args.TryGetValue("cidr", out string? cidr) || !Ipv4CidrRange.TryParse(cidr, out Ipv4CidrRange range))
            {
                return (null, "Invalid or missing IPv4 CIDR parameter.", "invalid_cidr");
            }

            string trimmedCidr = cidr!.Trim();
            if (!args.TryGetValue("timeout", out string? timeoutStr) || string.IsNullOrWhiteSpace(timeoutStr))
            {
                return (new ArpScanRequest(trimmedCidr, range, DefaultTimeoutSeconds), null, null);
            }

            if (!int.TryParse(timeoutStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int timeoutSeconds) || timeoutSeconds <= 0)
            {
                return (null, "Invalid timeout parameter. Expected a positive integer in seconds.", "invalid_timeout");
            }

            return (new ArpScanRequest(trimmedCidr, range, timeoutSeconds), null, null);
        }

        private Task ScanRangeAsync(Ipv4CidrRange range, string taskId, CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                var options = new ParallelOptions
                {
                    CancellationToken = cancellationToken,
                    MaxDegreeOfParallelism = MaxConcurrentProbes,
                };

                Parallel.ForEach(range.EnumerateAddresses(), options, ipAddress =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    ArpEntryOutput? entry = _arpProbe(ipAddress, cancellationToken);
                    if (entry is not null)
                    {
                        _messageManager.WriteNdJson(taskId, entry, ArpJsonContext.Default.ArpEntryOutput);
                    }
                });
            }, cancellationToken);
        }

        private static ArpEntryOutput? ProbeNativeArp(IPAddress ipAddress, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            if (!TryGetIpv4AddressUint(ipAddress, out uint destIp))
            {
                return CreateInvalidEntry(ipAddress, "Only IPv4 addresses are supported.");
            }

            try
            {
                byte[] macAddr = new byte[MacBufferLength];
                uint macAddrLen = MacBufferLength;
                uint result = SendARP(destIp, 0, macAddr, ref macAddrLen);
                if (result != 0)
                {
                    return null;
                }

                string? macString = FormatNonZeroMac(macAddr, macAddrLen);
                return macString is null
                    ? null
                    : new ArpEntryOutput { Ip = ipAddress.ToString(), Mac = macString, Status = "alive" };
            }
            catch (Exception ex)
            {
                return CreateInvalidEntry(ipAddress, ex.Message);
            }
        }

        private static bool TryGetIpv4AddressUint(IPAddress ipAddress, out uint destIp)
        {
            destIp = 0;
            if (ipAddress.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            Span<byte> ipBytes = stackalloc byte[Ipv4ByteLength];
            if (!ipAddress.TryWriteBytes(ipBytes, out int written) || written != Ipv4ByteLength)
            {
                return false;
            }

            destIp = MemoryMarshal.Read<uint>(ipBytes);
            return true;
        }

        private static string? FormatNonZeroMac(byte[] macAddr, uint macAddrLen)
        {
            if (macAddrLen == 0)
            {
                return null;
            }

            int length = (int)Math.Min(macAddrLen, (uint)macAddr.Length);
            ReadOnlySpan<byte> span = macAddr.AsSpan(0, length);
            foreach (byte b in span)
            {
                if (b != 0)
                {
                    return BitConverter.ToString(macAddr, 0, length);
                }
            }

            return null;
        }

        private static ArpEntryOutput CreateInvalidEntry(IPAddress ipAddress, string error) =>
            new()
            {
                Ip = ipAddress.ToString(),
                Status = "invalid",
                Error = error,
            };
    }
}
