using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Agent.Models
{
    // RFC 1928 Section 6: SOCKS5 Reply
    public class ConnectResponse
    {
        private const byte SocksVersion5 = 0x05;
        private const byte ReservedByte = 0x00;
        private const int HeaderLength = 4;
        private const int PortLength = 2;
        private static readonly byte[] DefaultLoopbackAddress = new byte[] { 0x7F, 0x00, 0x00, 0x01 };
        private static readonly byte[] UnspecifiedIPv4Address = new byte[] { 0x00, 0x00, 0x00, 0x00 };

        public ConnectResponseStatus status { get; set; }
        public byte addrtype { get; set; } = (byte)AddressType.IPv4;
        public byte[] bndaddr { get; set; } = new byte[] { 0x7F, 0x00, 0x00, 0x01 };
        public byte[] bndport { get; set; } = new byte[] { 0x00, 0x00 };

        public byte[] ToByte()
        {
            byte[] addr = bndaddr ?? DefaultLoopbackAddress;
            byte[] port = bndport ?? new byte[PortLength];
            byte[] buffer = new byte[HeaderLength + addr.Length + port.Length];

            buffer[0] = SocksVersion5;
            buffer[1] = (byte)status;
            buffer[2] = ReservedByte;
            buffer[3] = addrtype;
            addr.CopyTo(buffer, HeaderLength);
            port.CopyTo(buffer, HeaderLength + addr.Length);
            return buffer;
        }

        public static byte[] CreateReply(ConnectResponseStatus status, IPEndPoint? localEndPoint = null)
        {
            byte addrType = (byte)AddressType.IPv4;
            byte[] addrBytes = status == ConnectResponseStatus.Success ? DefaultLoopbackAddress : UnspecifiedIPv4Address;
            ushort port = 0;

            if (localEndPoint is not null)
            {
                IPAddress ip = localEndPoint.Address;
                if (ip.IsIPv4MappedToIPv6)
                {
                    ip = ip.MapToIPv4();
                }

                addrType = ip.AddressFamily == AddressFamily.InterNetworkV6
                    ? (byte)AddressType.IPv6
                    : (byte)AddressType.IPv4;
                addrBytes = ip.GetAddressBytes();
                port = (ushort)localEndPoint.Port;
            }

            byte[] buffer = new byte[HeaderLength + addrBytes.Length + PortLength];
            buffer[0] = SocksVersion5;
            buffer[1] = (byte)status;
            buffer[2] = ReservedByte;
            buffer[3] = addrType;
            addrBytes.CopyTo(buffer, HeaderLength);
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(HeaderLength + addrBytes.Length, PortLength), port);
            return buffer;
        }

        public static ConnectResponseStatus FromSocketError(SocketError error)
        {
            return error switch
            {
                SocketError.Success => ConnectResponseStatus.Success,
                SocketError.ConnectionRefused => ConnectResponseStatus.ConnectionRefused,
                SocketError.NetworkUnreachable or SocketError.NetworkDown => ConnectResponseStatus.NetworkUnreachable,
                SocketError.HostUnreachable or SocketError.HostNotFound or SocketError.HostDown or SocketError.NoData or SocketError.TryAgain => ConnectResponseStatus.HostUnreachable,
                SocketError.TimedOut => ConnectResponseStatus.TTLExpired,
                SocketError.AccessDenied => ConnectResponseStatus.ConnectionNotAllowed,
                SocketError.AddressFamilyNotSupported => ConnectResponseStatus.AddressTypeNotSupported,
                _ => ConnectResponseStatus.GeneralFailure
            };
        }
    }
}
