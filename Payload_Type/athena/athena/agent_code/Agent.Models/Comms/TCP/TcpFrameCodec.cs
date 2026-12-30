using System.Buffers.Binary;
using System.Text;

namespace Agent.Models
{
    /// <summary>
    /// Implements the official MythicC2Profiles/tcp length-prefixed chunked wire format.
    /// Each frame carries a 12-byte big-endian header: [chunkLen + 8][totalChunks][currentChunk].
    /// </summary>
    public static class TcpFrameCodec
    {
        public const int FrameHeaderSize = 12;
        public const int ChunkMetadataBytes = 8;
        public const int DefaultChunkSize = 32_768;
        public const int MaxChunkBytes = 16 * 1024 * 1024;
        private const int UuidByteLength = 36;
        private const int UuidBase64PrefixLength = 48;

        public static async Task WriteFramedMessageAsync(
            Stream stream,
            string base64Message,
            CancellationToken ct,
            int chunkSize = DefaultChunkSize)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(base64Message);
            if (chunkSize <= 0 || chunkSize > MaxChunkBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkSize), $"Chunk size must be between 1 and {MaxChunkBytes}.");
            }

            byte[] payload = Encoding.UTF8.GetBytes(base64Message);
            uint totalChunks = payload.Length == 0
                ? 1u
                : (uint)(((payload.Length - 1) / chunkSize) + 1);

            byte[] header = new byte[FrameHeaderSize];
            for (uint chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
            {
                int offset = checked((int)(chunkIndex * chunkSize));
                int length = Math.Min(chunkSize, payload.Length - offset);

                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), (uint)(length + ChunkMetadataBytes));
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), totalChunks);
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8, 4), chunkIndex);

                await stream.WriteAsync(header, ct).ConfigureAwait(false);
                if (length > 0)
                {
                    await stream.WriteAsync(payload.AsMemory(offset, length), ct).ConfigureAwait(false);
                }
            }

            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public static async Task<string?> ReadFramedMessageAsync(Stream stream, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] header = new byte[FrameHeaderSize];
            using var buffer = new MemoryStream();
            uint expectedChunk = 0;
            uint? expectedTotal = null;

            while (true)
            {
                bool hasHeader = await TryReadHeaderAsync(stream, header, expectedChunk == 0, ct).ConfigureAwait(false);
                if (!hasHeader)
                {
                    return null;
                }

                (int payloadLength, uint totalChunks, uint currentChunk) = ParseAndValidateHeader(header, expectedChunk, expectedTotal);
                expectedTotal ??= totalChunks;

                if (payloadLength > 0)
                {
                    byte[] chunk = new byte[payloadLength];
                    await stream.ReadExactlyAsync(chunk, ct).ConfigureAwait(false);
                    buffer.Write(chunk, 0, chunk.Length);
                }

                if (currentChunk + 1 == totalChunks)
                {
                    return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                }

                expectedChunk++;
            }
        }

        public static bool TryExtractAgentUuid(string base64Message, out string agentUuid)
        {
            agentUuid = string.Empty;
            if (string.IsNullOrWhiteSpace(base64Message))
            {
                return false;
            }

            ReadOnlySpan<char> trimmed = base64Message.AsSpan().Trim();
            Span<byte> decoded = trimmed.Length >= UuidBase64PrefixLength
                ? stackalloc byte[UuidByteLength]
                : new byte[(trimmed.Length / 4) * 3];

            ReadOnlySpan<char> slice = trimmed.Length >= UuidBase64PrefixLength
                ? trimmed[..UuidBase64PrefixLength]
                : trimmed;

            if (!Convert.TryFromBase64Chars(slice, decoded, out int bytesWritten) || bytesWritten < UuidByteLength)
            {
                return false;
            }

            string candidate = Encoding.ASCII.GetString(decoded[..UuidByteLength]);
            if (!Guid.TryParse(candidate, out _))
            {
                return false;
            }

            agentUuid = candidate;
            return true;
        }

        private static async Task<bool> TryReadHeaderAsync(
            Stream stream,
            byte[] header,
            bool allowCleanEof,
            CancellationToken ct)
        {
            int totalRead = 0;
            while (totalRead < FrameHeaderSize)
            {
                int read = await stream.ReadAsync(header.AsMemory(totalRead, FrameHeaderSize - totalRead), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    if (allowCleanEof && totalRead == 0)
                    {
                        return false;
                    }

                    throw new EndOfStreamException("TCP stream closed mid-frame.");
                }

                totalRead += read;
            }

            return true;
        }

        private static (int PayloadLength, uint TotalChunks, uint CurrentChunk) ParseAndValidateHeader(
            ReadOnlySpan<byte> header,
            uint expectedChunk,
            uint? expectedTotal)
        {
            uint framedSize = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            uint totalChunks = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
            uint currentChunk = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));

            if (framedSize < ChunkMetadataBytes)
            {
                throw new InvalidDataException($"Invalid TCP frame size {framedSize}: smaller than metadata header.");
            }

            uint payloadLength = framedSize - ChunkMetadataBytes;
            if (payloadLength > MaxChunkBytes)
            {
                throw new InvalidDataException($"Invalid TCP frame payload size {payloadLength}: exceeds max {MaxChunkBytes}.");
            }

            if (totalChunks == 0 || (expectedTotal.HasValue && totalChunks != expectedTotal.Value))
            {
                throw new InvalidDataException($"Invalid TCP frame totalChunks value {totalChunks}.");
            }

            if (currentChunk != expectedChunk || currentChunk >= totalChunks)
            {
                throw new InvalidDataException($"Out-of-order TCP frame chunk {currentChunk}; expected {expectedChunk} of {totalChunks}.");
            }

            return ((int)payloadLength, totalChunks, currentChunk);
        }
    }
}
