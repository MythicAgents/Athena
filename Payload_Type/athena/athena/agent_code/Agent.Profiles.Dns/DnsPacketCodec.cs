using System.Text;

namespace Agent.Profiles
{
    internal enum DnsAction : uint
    {
        AgentToServer = 0,
        ServerToAgent = 1,
        ReTransmit = 2,
        MessageLost = 3,
    }

    internal sealed class DnsPacket
    {
        public DnsAction Action { get; set; }
        public uint AgentSessionId { get; set; }
        public uint MessageId { get; set; }
        public uint TotalChunks { get; set; }
        public uint CurrentChunk { get; set; }
        public byte[] Data { get; set; } = [];
    }

    /// <summary>
    /// Proto3 and RFC 4648 base32 codec matching MythicC2Profiles/dns dns.proto.
    /// </summary>
    internal static class DnsPacketCodec
    {
        private const string Base32LowerAlphabet = "abcdefghijklmnopqrstuvwxyz234567";
        private const int MaxWireQueryLength = 254;
        private const int MaxDnsLabelLength = 63;

        private const int FieldAction = 1;
        private const int FieldAgentSessionId = 2;
        private const int FieldMessageId = 3;
        private const int FieldTotalChunks = 4;
        private const int FieldCurrentChunk = 5;
        private const int FieldData = 6;

        public static byte[] Marshal(DnsPacket packet)
        {
            ArgumentNullException.ThrowIfNull(packet);
            using var ms = new MemoryStream();

            WriteVarintField(ms, FieldAction, (uint)packet.Action);
            WriteVarintField(ms, FieldAgentSessionId, packet.AgentSessionId);
            WriteVarintField(ms, FieldMessageId, packet.MessageId);
            WriteVarintField(ms, FieldTotalChunks, packet.TotalChunks);
            WriteVarintField(ms, FieldCurrentChunk, packet.CurrentChunk);

            if (packet.Data.Length > 0)
            {
                WriteTag(ms, FieldData, wireType: 2);
                WriteVarint(ms, (uint)packet.Data.Length);
                ms.Write(packet.Data, 0, packet.Data.Length);
            }

            return ms.ToArray();
        }

        public static bool TryUnmarshal(ReadOnlySpan<byte> bytes, out DnsPacket? packet)
        {
            packet = null;
            var result = new DnsPacket();
            int offset = 0;

            while (offset < bytes.Length)
            {
                if (!TryReadVarint(bytes, ref offset, out ulong tag))
                {
                    return false;
                }

                int fieldNumber = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);
                if (fieldNumber == 0 || !ReadField(bytes, ref offset, fieldNumber, wireType, result))
                {
                    return false;
                }
            }

            packet = result;
            return true;
        }

        public static string EncodeBase32LowerNoPadding(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(((data.Length * 8) + 4) / 5);
            int buffer = 0;
            int bitsLeft = 0;

            foreach (byte b in data)
            {
                buffer = (buffer << 8) | b;
                bitsLeft += 8;
                while (bitsLeft >= 5)
                {
                    bitsLeft -= 5;
                    sb.Append(Base32LowerAlphabet[(buffer >> bitsLeft) & 0x1F]);
                }
            }

            if (bitsLeft > 0)
            {
                sb.Append(Base32LowerAlphabet[(buffer << (5 - bitsLeft)) & 0x1F]);
            }

            return sb.ToString();
        }

        public static bool TryDecodeBase32NoPadding(string text, out byte[] data)
        {
            data = [];
            if (string.IsNullOrEmpty(text))
            {
                return true;
            }

            var output = new List<byte>((text.Length * 5) / 8);
            int buffer = 0;
            int bitsLeft = 0;

            foreach (char ch in text)
            {
                int value = DecodeBase32Char(ch);
                if (value < 0)
                {
                    return false;
                }

                buffer = (buffer << 5) | value;
                bitsLeft += 5;
                if (bitsLeft >= 8)
                {
                    bitsLeft -= 8;
                    output.Add((byte)((buffer >> bitsLeft) & 0xFF));
                }
            }

            data = output.ToArray();
            return true;
        }

        public static string BuildQueryFqdn(DnsPacket packet, string domain, int maxSubdomainLength)
        {
            string trimmedDomain = domain.Trim().Trim('.');
            int labelLimit = Math.Clamp(maxSubdomainLength, 1, MaxDnsLabelLength);
            string encoded = EncodeBase32LowerNoPadding(Marshal(packet));

            var sb = new StringBuilder(encoded.Length + (encoded.Length / labelLimit) + trimmedDomain.Length + 4);
            for (int i = 0; i < encoded.Length; i += labelLimit)
            {
                int len = Math.Min(labelLimit, encoded.Length - i);
                sb.Append(encoded, i, len);
                sb.Append('.');
            }

            sb.Append(trimmedDomain);
            sb.Append('.');
            return sb.ToString();
        }

        public static int CalculateMaxDataBytes(string domain, int maxQueryLength, int maxSubdomainLength)
        {
            string trimmedDomain = domain.Trim().Trim('.');
            if (string.IsNullOrEmpty(trimmedDomain))
            {
                throw new ArgumentException("DNS domain cannot be empty.", nameof(domain));
            }

            int queryLimit = Math.Min(maxQueryLength, MaxWireQueryLength);
            int labelLimit = Math.Clamp(maxSubdomainLength, 1, MaxDnsLabelLength);
            byte[] headerOnly = Marshal(new DnsPacket
            {
                Action = DnsAction.ServerToAgent,
                AgentSessionId = uint.MaxValue,
                MessageId = uint.MaxValue,
                TotalChunks = uint.MaxValue,
                CurrentChunk = uint.MaxValue,
            });

            int maxFit = 0;
            for (int dataLen = 1; dataLen < queryLimit; dataLen++)
            {
                int protoLen = headerOnly.Length + 1 + VarintSize((uint)dataLen) + dataLen;
                int b32Len = ((protoLen * 8) + 4) / 5;
                int labelDots = (b32Len - 1) / labelLimit;
                int fqdnLen = b32Len + labelDots + 1 + trimmedDomain.Length + 1;
                if (fqdnLen > queryLimit)
                {
                    break;
                }

                maxFit = dataLen;
            }

            if (maxFit < 1)
            {
                throw new ArgumentException(
                    $"DNS domain '{trimmedDomain}' leaves no room for data within max_query_length={queryLimit}.",
                    nameof(domain));
            }

            return maxFit;
        }

        private static bool ReadField(
            ReadOnlySpan<byte> bytes,
            ref int offset,
            int fieldNumber,
            int wireType,
            DnsPacket target)
        {
            if (fieldNumber is >= FieldAction and <= FieldCurrentChunk)
            {
                if (wireType != 0 || !TryReadVarint(bytes, ref offset, out ulong val))
                {
                    return false;
                }

                AssignScalarField(target, fieldNumber, (uint)val);
                return true;
            }

            if (fieldNumber == FieldData)
            {
                if (wireType != 2 || !TryReadLengthDelimited(bytes, ref offset, out ReadOnlySpan<byte> slice))
                {
                    return false;
                }

                target.Data = slice.ToArray();
                return true;
            }

            return SkipUnknownField(bytes, ref offset, wireType);
        }

        private static void AssignScalarField(DnsPacket target, int fieldNumber, uint value)
        {
            switch (fieldNumber)
            {
                case FieldAction:
                    target.Action = (DnsAction)value;
                    break;
                case FieldAgentSessionId:
                    target.AgentSessionId = value;
                    break;
                case FieldMessageId:
                    target.MessageId = value;
                    break;
                case FieldTotalChunks:
                    target.TotalChunks = value;
                    break;
                case FieldCurrentChunk:
                    target.CurrentChunk = value;
                    break;
            }
        }

        private static bool SkipUnknownField(ReadOnlySpan<byte> bytes, ref int offset, int wireType)
        {
            switch (wireType)
            {
                case 0:
                    return TryReadVarint(bytes, ref offset, out _);
                case 1:
                    return Advance(bytes.Length, ref offset, 8);
                case 2:
                    return TryReadLengthDelimited(bytes, ref offset, out _);
                case 5:
                    return Advance(bytes.Length, ref offset, 4);
                default:
                    return false;
            }
        }

        private static bool Advance(int totalLength, ref int offset, int count)
        {
            if (count < 0 || totalLength - offset < count)
            {
                return false;
            }

            offset += count;
            return true;
        }

        private static bool TryReadLengthDelimited(ReadOnlySpan<byte> bytes, ref int offset, out ReadOnlySpan<byte> slice)
        {
            slice = default;
            if (!TryReadVarint(bytes, ref offset, out ulong length) || length > int.MaxValue)
            {
                return false;
            }

            int count = (int)length;
            if (bytes.Length - offset < count)
            {
                return false;
            }

            slice = bytes.Slice(offset, count);
            offset += count;
            return true;
        }

        private static void WriteVarintField(Stream stream, int fieldNumber, uint value)
        {
            if (value == 0)
            {
                return;
            }

            WriteTag(stream, fieldNumber, wireType: 0);
            WriteVarint(stream, value);
        }

        private static void WriteTag(Stream stream, int fieldNumber, int wireType)
        {
            WriteVarint(stream, (uint)((fieldNumber << 3) | wireType));
        }

        private static void WriteVarint(Stream stream, uint value)
        {
            while (value >= 0x80)
            {
                stream.WriteByte((byte)((value & 0x7F) | 0x80));
                value >>= 7;
            }

            stream.WriteByte((byte)value);
        }

        private static int VarintSize(uint value)
        {
            int size = 1;
            while (value >= 0x80)
            {
                size++;
                value >>= 7;
            }

            return size;
        }

        private static bool TryReadVarint(ReadOnlySpan<byte> bytes, ref int offset, out ulong value)
        {
            value = 0;
            int shift = 0;
            while (offset < bytes.Length && shift < 64)
            {
                byte b = bytes[offset++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return true;
                }

                shift += 7;
            }

            return false;
        }

        private static int DecodeBase32Char(char ch)
        {
            if (ch is >= 'a' and <= 'z')
            {
                return ch - 'a';
            }

            if (ch is >= 'A' and <= 'Z')
            {
                return ch - 'A';
            }

            if (ch is >= '2' and <= '7')
            {
                return (ch - '2') + 26;
            }

            return -1;
        }
    }
}
