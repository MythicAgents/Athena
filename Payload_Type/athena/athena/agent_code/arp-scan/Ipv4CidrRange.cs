using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Agent
{
    /// <summary>
    /// Represents a parsed IPv4 CIDR address range and enumerates its member addresses.
    /// Non-zero host bits in the input (e.g., <c>192.168.1.10/24</c>) are masked to the network address,
    /// and bare IPv4 addresses without a prefix length are treated as <c>/32</c>.
    /// </summary>
    internal readonly struct Ipv4CidrRange
    {
        private const int Ipv4ByteLength = 4;
        private const int Ipv4BitLength = 32;
        private const int DottedQuadParts = 4;

        public uint Start { get; }
        public uint End { get; }
        public int PrefixLength { get; }

        private Ipv4CidrRange(uint start, uint end, int prefixLength)
        {
            Start = start;
            End = end;
            PrefixLength = prefixLength;
        }

        public static bool TryParse(string? input, out Ipv4CidrRange range)
        {
            range = default;
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }

            string trimmed = input.Trim();
            string[] parts = trimmed.Split('/');
            if (parts.Length > 2 || !TryParseIpv4(parts[0], out uint ipValue))
            {
                return false;
            }

            if (!TryParsePrefixLength(parts, out int prefixLength))
            {
                return false;
            }

            uint netmask = prefixLength == 0 ? 0u : uint.MaxValue << (Ipv4BitLength - prefixLength);
            uint start = ipValue & netmask;
            uint end = start | ~netmask;
            range = new Ipv4CidrRange(start, end, prefixLength);
            return true;
        }

        public IEnumerable<IPAddress> EnumerateAddresses()
        {
            for (ulong current = Start; current <= End; current++)
            {
                yield return ToIPAddress((uint)current);
            }
        }

        private static bool TryParseIpv4(string addressText, out uint value)
        {
            value = 0;
            if (addressText.Split('.').Length != DottedQuadParts)
            {
                return false;
            }

            if (!IPAddress.TryParse(addressText, out IPAddress? ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            Span<byte> bytes = stackalloc byte[Ipv4ByteLength];
            if (!ip.TryWriteBytes(bytes, out int written) || written != Ipv4ByteLength)
            {
                return false;
            }

            value = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            return true;
        }

        private static bool TryParsePrefixLength(string[] parts, out int prefixLength)
        {
            if (parts.Length == 1)
            {
                prefixLength = Ipv4BitLength;
                return true;
            }

            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefixLength))
            {
                return false;
            }

            return prefixLength is >= 0 and <= Ipv4BitLength;
        }

        private static IPAddress ToIPAddress(uint value)
        {
            Span<byte> bytes = stackalloc byte[Ipv4ByteLength];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return new IPAddress(bytes);
        }
    }
}
