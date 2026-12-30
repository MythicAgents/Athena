using System.Buffers.Binary;
using System.Text;

namespace Agent.Profiles
{
    internal enum DnsRecordType : ushort
    {
        A = 1,
        TXT = 16,
        AAAA = 28,
        OPT = 41,
    }

    internal sealed record DnsResourceRecord(
        string Name,
        DnsRecordType Type,
        byte[] RData,
        IReadOnlyList<string>? TxtStrings = null);

    internal sealed record DnsWireResponse(
        ushort TransactionId,
        int RCode,
        bool Truncated,
        IReadOnlyList<DnsResourceRecord> Answers);

    /// <summary>
    /// Minimal RFC 1035/6891 DNS wire codec and MythicC2Profiles/dns answer parser.
    /// </summary>
    internal static class DnsWireCodec
    {
        private const int HeaderLength = 12;
        private const ushort FlagQueryResponse = 0x8000;
        private const ushort FlagTruncated = 0x0200;
        private const ushort FlagRecursionDesired = 0x0100;
        private const ushort RCodeMask = 0x000F;
        private const ushort ClassInternet = 1;
        private const int MaxPointerHops = 64;
        private const int Ipv4ChunkDataBytes = 3;
        private const int Ipv6ChunkDataBytes = 15;
        private const int MaxTxtActionLength = 4;

        public static byte[] BuildQuery(
            ushort transactionId,
            string fqdn,
            DnsRecordType qType,
            ushort ednsPayloadSize = 4096)
        {
            using var ms = new MemoryStream();
            Span<byte> header = stackalloc byte[HeaderLength];
            BinaryPrimitives.WriteUInt16BigEndian(header[..2], transactionId);
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2, 2), FlagRecursionDesired);
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(4, 2), 1); // QDCOUNT
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(6, 2), 0); // ANCOUNT
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(8, 2), 0); // NSCOUNT
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(10, 2), 1); // ARCOUNT (EDNS0 OPT)
            ms.Write(header);

            WriteDomainName(ms, fqdn);
            WriteUInt16(ms, (ushort)qType);
            WriteUInt16(ms, ClassInternet);

            // RFC 6891 EDNS0 OPT pseudo-record.
            ms.WriteByte(0x00);
            WriteUInt16(ms, (ushort)DnsRecordType.OPT);
            WriteUInt16(ms, ednsPayloadSize);
            ms.Write(stackalloc byte[4]); // extended RCODE, version, flags
            WriteUInt16(ms, 0); // RDLENGTH

            return ms.ToArray();
        }

        public static bool TryParseResponse(ReadOnlySpan<byte> packet, out DnsWireResponse? response)
        {
            response = null;
            if (packet.Length < HeaderLength)
            {
                return false;
            }

            ushort txId = BinaryPrimitives.ReadUInt16BigEndian(packet[..2]);
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
            if ((flags & FlagQueryResponse) == 0)
            {
                return false;
            }

            if ((flags & FlagTruncated) != 0)
            {
                // Byte-truncated TC=1 packets carry unusable partial trailing RRs.
                // Surface the truncation immediately so the caller falls back to TCP
                // instead of failing while parsing the cut-off records.
                response = new DnsWireResponse(txId, flags & RCodeMask, Truncated: true, Array.Empty<DnsResourceRecord>());
                return true;
            }

            ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(4, 2));
            ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(6, 2));
            int offset = HeaderLength;

            if (!SkipQuestions(packet, ref offset, qdCount))
            {
                return false;
            }

            var answers = new List<DnsResourceRecord>(anCount);
            for (int i = 0; i < anCount; i++)
            {
                if (!TryReadAnswerRecord(packet, ref offset, out DnsResourceRecord? record) || record is null)
                {
                    return false;
                }

                answers.Add(record);
            }

            response = new DnsWireResponse(txId, flags & RCodeMask, (flags & FlagTruncated) != 0, answers);
            return true;
        }

        public static bool TryExtractServerAck(
            DnsWireResponse response,
            string expectedFqdn,
            DnsRecordType qType,
            out DnsAction action)
        {
            action = DnsAction.AgentToServer;
            if (response.RCode != 0 || response.Answers.Count != 1)
            {
                return false;
            }

            DnsResourceRecord answer = response.Answers[0];
            if (!NamesEqual(answer.Name, expectedFqdn))
            {
                return false;
            }

            return TryReadActionFromRecord(answer, qType, out action);
        }

        public static bool TryExtractServerChunk(
            DnsWireResponse response,
            string expectedFqdn,
            DnsRecordType qType,
            out DnsAction action,
            out DnsPacket? packet)
        {
            action = DnsAction.AgentToServer;
            packet = null;
            // TC=1 is invalid over TCP: the response is incomplete even if some
            // answers made it into the buffer.
            if (response.RCode != 0 || response.Truncated || response.Answers.Count < 1 || !NamesEqual(response.Answers[0].Name, expectedFqdn))
            {
                return false;
            }

            if (qType == DnsRecordType.TXT)
            {
                return TryExtractTxtChunk(response.Answers, out action, out packet);
            }

            return TryExtractAddressChunk(response.Answers, qType, out action, out packet);
        }

        public static DnsRecordType ParseRecordType(string? recordType) =>
            recordType?.Trim().ToUpperInvariant() switch
            {
                "A" => DnsRecordType.A,
                "TXT" => DnsRecordType.TXT,
                "AAAA" => DnsRecordType.AAAA,
                _ => DnsRecordType.A,
            };

        private static bool TryExtractAddressChunk(
            IReadOnlyList<DnsResourceRecord> answers,
            DnsRecordType qType,
            out DnsAction action,
            out DnsPacket? packet)
        {
            action = DnsAction.AgentToServer;
            packet = null;
            int expectedLen = qType == DnsRecordType.A ? 4 : 16;
            int dataBytesPerRecord = qType == DnsRecordType.A ? Ipv4ChunkDataBytes : Ipv6ChunkDataBytes;
            var slots = new byte[answers.Count][];
            bool sawAction = false;

            foreach (DnsResourceRecord rr in answers)
            {
                if (rr.Type != qType || rr.RData.Length != expectedLen)
                {
                    return false;
                }

                byte order = rr.RData[0];
                if (order >= slots.Length || slots[order] is not null)
                {
                    return false;
                }

                if (order == 0)
                {
                    action = (DnsAction)rr.RData[^1];
                    sawAction = true;
                }

                slots[order] = rr.RData[1..];
            }

            if (!sawAction)
            {
                return false;
            }

            if (action is DnsAction.MessageLost or DnsAction.ReTransmit)
            {
                return true;
            }

            if (answers.Count < 2)
            {
                return false;
            }

            byte[]? combined = ReassembleOrderedSlots(slots);
            if (combined is null || !TryStripPkcs7Padding(combined, dataBytesPerRecord, out ReadOnlySpan<byte> unpadded))
            {
                return false;
            }

            return DnsPacketCodec.TryUnmarshal(unpadded, out packet);
        }

        private static bool TryExtractTxtChunk(
            IReadOnlyList<DnsResourceRecord> answers,
            out DnsAction action,
            out DnsPacket? packet)
        {
            action = DnsAction.AgentToServer;
            packet = null;
            bool sawAction = false;
            byte[]? payloadBytes = null;

            foreach (DnsResourceRecord rr in answers)
            {
                if (rr.Type != DnsRecordType.TXT || rr.TxtStrings is null)
                {
                    continue;
                }

                if (rr.TxtStrings.Count == 1 &&
                    rr.TxtStrings[0].Length < MaxTxtActionLength &&
                    uint.TryParse(rr.TxtStrings[0], out uint parsedAction))
                {
                    action = (DnsAction)parsedAction;
                    sawAction = true;
                    continue;
                }

                string combined = string.Concat(rr.TxtStrings);
                if (!TryDecodeBase64(combined, out payloadBytes))
                {
                    return false;
                }
            }

            if (!sawAction)
            {
                return false;
            }

            if (action is DnsAction.MessageLost or DnsAction.ReTransmit)
            {
                return true;
            }

            return payloadBytes is not null && DnsPacketCodec.TryUnmarshal(payloadBytes, out packet);
        }

        private static bool TryReadActionFromRecord(DnsResourceRecord answer, DnsRecordType qType, out DnsAction action)
        {
            action = DnsAction.AgentToServer;
            if (answer.Type != qType)
            {
                return false;
            }

            if (qType == DnsRecordType.A && answer.RData.Length == 4)
            {
                action = (DnsAction)answer.RData[3];
                return true;
            }

            if (qType == DnsRecordType.AAAA && answer.RData.Length == 16)
            {
                action = (DnsAction)answer.RData[15];
                return true;
            }

            if (qType == DnsRecordType.TXT && answer.TxtStrings is { Count: > 0 } &&
                uint.TryParse(answer.TxtStrings[0], out uint parsed))
            {
                action = (DnsAction)parsed;
                return true;
            }

            return false;
        }

        private static byte[]? ReassembleOrderedSlots(byte[][] slots)
        {
            int totalLength = 0;
            for (int i = 1; i < slots.Length; i++)
            {
                if (slots[i] is null)
                {
                    return null;
                }

                totalLength += slots[i].Length;
            }

            byte[] combined = new byte[totalLength];
            int offset = 0;
            for (int i = 1; i < slots.Length; i++)
            {
                Buffer.BlockCopy(slots[i], 0, combined, offset, slots[i].Length);
                offset += slots[i].Length;
            }

            return combined;
        }

        private static bool TryStripPkcs7Padding(byte[] combined, int maxPadBytes, out ReadOnlySpan<byte> unpadded)
        {
            unpadded = default;
            if (combined.Length == 0)
            {
                return false;
            }

            byte padLen = combined[^1];
            if (padLen == 0 || padLen > maxPadBytes || padLen > combined.Length)
            {
                return false;
            }

            unpadded = combined.AsSpan(0, combined.Length - padLen);
            return true;
        }

        private static bool SkipQuestions(ReadOnlySpan<byte> packet, ref int offset, int qdCount)
        {
            for (int i = 0; i < qdCount; i++)
            {
                if (!TryReadDomainName(packet, ref offset, out _))
                {
                    return false;
                }

                if (packet.Length - offset < 4)
                {
                    return false;
                }

                offset += 4; // QTYPE + QCLASS
            }

            return true;
        }

        private static bool TryReadAnswerRecord(ReadOnlySpan<byte> packet, ref int offset, out DnsResourceRecord? record)
        {
            record = null;
            if (!TryReadDomainName(packet, ref offset, out string name) || packet.Length - offset < 10)
            {
                return false;
            }

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            ushort rdLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 8, 2));
            offset += 10;

            if (packet.Length - offset < rdLength)
            {
                return false;
            }

            ReadOnlySpan<byte> rdata = packet.Slice(offset, rdLength);
            offset += rdLength;

            IReadOnlyList<string>? txtStrings = null;
            if ((DnsRecordType)type == DnsRecordType.TXT && !TryParseTxtStrings(rdata, out txtStrings))
            {
                return false;
            }

            record = new DnsResourceRecord(name, (DnsRecordType)type, rdata.ToArray(), txtStrings);
            return true;
        }

        private static bool TryParseTxtStrings(ReadOnlySpan<byte> rdata, out IReadOnlyList<string>? txtStrings)
        {
            txtStrings = null;
            var parts = new List<string>();
            int offset = 0;

            while (offset < rdata.Length)
            {
                int len = rdata[offset++];
                if (rdata.Length - offset < len)
                {
                    return false;
                }

                parts.Add(Encoding.UTF8.GetString(rdata.Slice(offset, len)));
                offset += len;
            }

            txtStrings = parts;
            return true;
        }

        private static bool TryReadDomainName(ReadOnlySpan<byte> packet, ref int offset, out string name)
        {
            name = string.Empty;
            var sb = new StringBuilder();
            int cursor = offset;
            bool jumped = false;
            bool terminated = false;
            int hops = 0;

            while (cursor < packet.Length)
            {
                byte len = packet[cursor];
                if (len == 0)
                {
                    cursor++;
                    terminated = true;
                    break;
                }

                if ((len & 0xC0) == 0xC0)
                {
                    if (++hops > MaxPointerHops || cursor + 1 >= packet.Length)
                    {
                        return false;
                    }

                    int pointer = ((len & 0x3F) << 8) | packet[cursor + 1];
                    if (pointer >= packet.Length)
                    {
                        return false;
                    }

                    if (!jumped)
                    {
                        offset = cursor + 2;
                        jumped = true;
                    }

                    cursor = pointer;
                    continue;
                }

                cursor++;
                if ((len & 0xC0) != 0 || packet.Length - cursor < len)
                {
                    return false;
                }

                sb.Append(Encoding.ASCII.GetString(packet.Slice(cursor, len)));
                sb.Append('.');
                cursor += len;
            }

            if (!terminated)
            {
                // A name without the 0x00 root terminator is malformed (e.g. a
                // truncated tail) rather than a valid empty continuation.
                return false;
            }

            if (!jumped)
            {
                offset = cursor;
            }

            name = sb.Length == 0 ? "." : sb.ToString();
            return true;
        }

        private static void WriteDomainName(Stream stream, string fqdn)
        {
            string trimmed = fqdn.Trim().Trim('.');
            if (!string.IsNullOrEmpty(trimmed))
            {
                foreach (string label in trimmed.Split('.'))
                {
                    byte[] bytes = Encoding.ASCII.GetBytes(label);
                    stream.WriteByte((byte)bytes.Length);
                    stream.Write(bytes, 0, bytes.Length);
                }
            }

            stream.WriteByte(0x00);
        }

        private static void WriteUInt16(Stream stream, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
            stream.Write(buf);
        }

        private static bool TryDecodeBase64(string text, out byte[] bytes)
        {
            try
            {
                bytes = Convert.FromBase64String(text);
                return true;
            }
            catch (FormatException)
            {
                bytes = [];
                return false;
            }
        }

        private static bool NamesEqual(string left, string right) =>
            string.Equals(left.TrimEnd('.'), right.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }
}
