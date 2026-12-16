using Agent.Utilities;
using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Agent.Models
{
    public class ConnectionOptions
    {
        private const byte SocksVersion5 = 0x05;
        private const byte CommandConnect = 0x01;
        private const int MinHeaderLength = 4;
        private const int IPv4AddressLength = 4;
        private const int IPv6AddressLength = 16;
        private const int PortLength = 2;
        private const int IPv4PacketMinLength = MinHeaderLength + IPv4AddressLength + PortLength;
        private const int IPv6PacketMinLength = MinHeaderLength + IPv6AddressLength + PortLength;
        private const int MaxStackBase64DecodedBytes = 512;

        public byte addressType { get; set; }
        public IPAddress? ip { get; set; }
        public int port { get; set; }
        public int server_id { get; set; }
        public string host { get; set; } = string.Empty;
        public ConnectResponseStatus ErrorStatus { get; private set; } = ConnectResponseStatus.Success;
        private byte[]? packetBytes;

        public ConnectionOptions()
        {
        }

        public ConnectionOptions(ServerDatagram sm)
        {
            ArgumentNullException.ThrowIfNull(sm);
            this.server_id = sm.server_id;
            this.packetBytes = sm.bdata is { Length: > 0 }
                ? sm.bdata
                : Misc.Base64DecodeToByteArray(sm.data);
        }

        public bool Parse()
        {
            if (this.packetBytes is null)
            {
                this.ErrorStatus = ConnectResponseStatus.ProtocolError;
                return false;
            }

            return Parse(this.packetBytes.AsSpan());
        }

        public bool Parse(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < MinHeaderLength || packet[0] != SocksVersion5 || packet[1] != CommandConnect)
            {
                this.ErrorStatus = ConnectResponseStatus.ProtocolError;
                return false;
            }

            this.addressType = packet[3];
            return (AddressType)this.addressType switch
            {
                AddressType.IPv4 => ParseIPv4(packet),
                AddressType.DomainName => ParseDomainName(packet),
                AddressType.IPv6 => ParseIPv6(packet),
                _ => Fail(ConnectResponseStatus.AddressTypeNotSupported)
            };
        }

        public static bool TryParseFromBase64(
            string? base64Data,
            int serverId,
            out ConnectionOptions? options,
            out ConnectResponseStatus errorStatus)
        {
            options = null;
            if (string.IsNullOrEmpty(base64Data))
            {
                errorStatus = ConnectResponseStatus.ProtocolError;
                return false;
            }

            int maxDecodedLength = ((base64Data.Length * 3) / 4) + 3;
            byte[]? rented = null;
            Span<byte> buffer = maxDecodedLength <= MaxStackBase64DecodedBytes
                ? stackalloc byte[MaxStackBase64DecodedBytes]
                : (rented = ArrayPool<byte>.Shared.Rent(maxDecodedLength));

            try
            {
                if (!Convert.TryFromBase64String(base64Data, buffer, out int bytesWritten))
                {
                    errorStatus = ConnectResponseStatus.ProtocolError;
                    return false;
                }

                return TryParse(buffer.Slice(0, bytesWritten), serverId, out options, out errorStatus);
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        public static bool TryParse(
            ReadOnlySpan<byte> packet,
            int serverId,
            out ConnectionOptions? options,
            out ConnectResponseStatus errorStatus)
        {
            var parsed = new ConnectionOptions { server_id = serverId };
            if (!parsed.Parse(packet))
            {
                options = null;
                errorStatus = parsed.ErrorStatus;
                return false;
            }

            options = parsed;
            errorStatus = ConnectResponseStatus.Success;
            return true;
        }

        private bool ParseIPv4(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < IPv4PacketMinLength)
            {
                return Fail(ConnectResponseStatus.ProtocolError);
            }

            int parsedPort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(MinHeaderLength + IPv4AddressLength, PortLength));
            if (parsedPort == 0)
            {
                return Fail(ConnectResponseStatus.ProtocolError);
            }

            this.ip = new IPAddress(packet.Slice(MinHeaderLength, IPv4AddressLength));
            this.host = this.ip.ToString();
            this.port = parsedPort;
            this.ErrorStatus = ConnectResponseStatus.Success;
            return true;
        }

        private bool ParseDomainName(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < MinHeaderLength + 1)
            {
                return Fail(ConnectResponseStatus.ProtocolError);
            }

            int domainLength = packet[MinHeaderLength];
            int portOffset = MinHeaderLength + 1 + domainLength;
            if (domainLength == 0 || packet.Length < portOffset + PortLength)
            {
                return Fail(ConnectResponseStatus.ProtocolError);
            }

            int parsedPort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(portOffset, PortLength));
            if (parsedPort == 0)
            {
                return Fail(ConnectResponseStatus.ProtocolError);
            }

            string domainName = Encoding.UTF8.GetString(packet.Slice(MinHeaderLength + 1, domainLength));
            this.host = domainName;
            this.port = parsedPort;
            this.ip = IPAddress.TryParse(domainName, out var literalIp) ? literalIp : null;
            this.ErrorStatus = ConnectResponseStatus.Success;
            return true;
        }

        private bool ParseIPv6(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < IPv6PacketMinLength)
            {
                return Fail(ConnectResponseStatus.ProtocolError);
            }

            int parsedPort = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(MinHeaderLength + IPv6AddressLength, PortLength));
            if (parsedPort == 0)
            {
                return Fail(ConnectResponseStatus.ProtocolError);
            }

            this.ip = new IPAddress(packet.Slice(MinHeaderLength, IPv6AddressLength));
            this.host = this.ip.ToString();
            this.port = parsedPort;
            this.ErrorStatus = ConnectResponseStatus.Success;
            return true;
        }

        private bool Fail(ConnectResponseStatus status)
        {
            this.ErrorStatus = status;
            return false;
        }
    }
}
