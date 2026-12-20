using System.Buffers;
using System.Security.Cryptography;
using Agent.Models;

namespace Agent.Utilities
{
    public enum UploadChunkStatus
    {
        Process,
        Duplicate,
        Error,
    }

    public readonly record struct UploadChunkValidation(
        UploadChunkStatus Status,
        byte[] Bytes,
        string ErrorMessage,
        string ErrorCode = "");

    public static class FileTransferHelper
    {
        public const int DefaultStatusBarWidth = 50;

        /// <summary>
        /// Calculates the total number of chunks required to transfer <paramref name="byteLength"/>
        /// bytes using <paramref name="chunkSize"/>-byte chunks. Returns 1 for zero-byte files so
        /// empty files can be transferred cleanly, and 0 for invalid inputs or int32 overflow.
        /// </summary>
        public static int CalculateTotalChunks(long byteLength, int chunkSize)
        {
            if (chunkSize <= 0 || byteLength < 0)
            {
                return 0;
            }

            if (byteLength == 0)
            {
                return 1;
            }

            long totalChunks = (byteLength + chunkSize - 1) / chunkSize;
            return totalChunks > int.MaxValue ? 0 : (int)totalChunks;
        }

        /// <summary>
        /// Reads up to <paramref name="maxBytes"/> bytes from <paramref name="stream"/> starting at
        /// <paramref name="offset"/>, looping until filled or EOF to avoid silent truncation on
        /// short reads, and returns the Base64-encoded chunk using pooled memory.
        /// </summary>
        public static string ReadChunkBase64(
            Stream stream,
            long offset,
            int maxBytes,
            out int bytesRead,
            IncrementalHash? hasher = null)
        {
            if (maxBytes <= 0)
            {
                bytesRead = 0;
                return string.Empty;
            }

            if (stream.CanSeek && stream.Position != offset)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                bytesRead = stream.ReadAtLeast(buffer.AsSpan(0, maxBytes), maxBytes, throwOnEndOfStream: false);
                if (bytesRead == 0)
                {
                    return string.Empty;
                }

                hasher?.AppendData(buffer, 0, bytesRead);
                return Convert.ToBase64String(buffer, 0, bytesRead);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Async variant of <see cref="ReadChunkBase64"/> that loops until <paramref name="maxBytes"/>
        /// bytes are read or EOF is reached (critical for network streams like SFTP).
        /// </summary>
        public static async Task<(string ChunkBase64, int BytesRead)> ReadChunkBase64Async(
            Stream stream,
            long offset,
            int maxBytes,
            CancellationToken cancellationToken = default,
            IncrementalHash? hasher = null)
        {
            if (maxBytes <= 0)
            {
                return (string.Empty, 0);
            }

            if (stream.CanSeek && stream.Position != offset)
            {
                stream.Seek(offset, SeekOrigin.Begin);
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                int bytesRead = await stream.ReadAtLeastAsync(
                    buffer.AsMemory(0, maxBytes),
                    maxBytes,
                    throwOnEndOfStream: false,
                    cancellationToken).ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    return (string.Empty, 0);
                }

                hasher?.AppendData(buffer, 0, bytesRead);
                return (Convert.ToBase64String(buffer, 0, bytesRead), bytesRead);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Validates an incoming server upload chunk response: checks server status, initializes
        /// <paramref name="totalChunks"/>, detects duplicate or out-of-order chunks, and decodes Base64.
        /// </summary>
        public static UploadChunkValidation ValidateUploadChunk(
            ServerTaskingResponse response,
            int expectedChunkNum,
            ref int totalChunks)
        {
            if (!string.IsNullOrEmpty(response.status) &&
                !string.Equals(response.status, "success", StringComparison.OrdinalIgnoreCase))
            {
                return Error($"Server returned error status: {response.status}", "server_error");
            }

            if (totalChunks == 0)
            {
                if (response.total_chunks <= 0)
                {
                    return Error("Failed to get number of chunks", "invalid_chunks");
                }

                totalChunks = response.total_chunks;
            }

            if (response.chunk_num > 0)
            {
                if (response.chunk_num < expectedChunkNum)
                {
                    return new UploadChunkValidation(UploadChunkStatus.Duplicate, Array.Empty<byte>(), string.Empty);
                }

                if (response.chunk_num > expectedChunkNum || response.chunk_num > totalChunks)
                {
                    return Error(
                        $"Unexpected chunk {response.chunk_num}; expected {expectedChunkNum} of {totalChunks}.",
                        "unexpected_chunk");
                }
            }

            if (string.IsNullOrEmpty(response.chunk_data))
            {
                return Error("No chunk data received.", "missing_chunk_data");
            }

            try
            {
                byte[] decoded = Convert.FromBase64String(response.chunk_data);
                return new UploadChunkValidation(UploadChunkStatus.Process, decoded, string.Empty);
            }
            catch (FormatException ex)
            {
                return Error($"Failed to decode chunk data: {ex.Message}", "invalid_base64");
            }
        }

        private static UploadChunkValidation Error(string message, string code) =>
            new(UploadChunkStatus.Error, Array.Empty<byte>(), message, code);

        /// <summary>
        /// Returns true when <paramref name="filename"/> is a safe single-segment filename
        /// (no path separators, not rooted, and not "." or "..").
        /// </summary>
        public static bool IsValidUploadFilename(string? filename)
        {
            if (string.IsNullOrWhiteSpace(filename))
            {
                return false;
            }

            if (filename == "." || filename == "..")
            {
                return false;
            }

            return !Path.IsPathRooted(filename)
                && !filename.Contains('/')
                && !filename.Contains('\\');
        }

        /// <summary>
        /// Formats a progress bar for <paramref name="completedChunks"/> out of <paramref name="totalChunks"/>.
        /// </summary>
        public static string FormatProgressBar(int completedChunks, int totalChunks, int width = DefaultStatusBarWidth)
        {
            if (totalChunks <= 0)
            {
                return $"[{new string('-', width)}] 0%";
            }

            double progress = Math.Clamp((double)completedChunks / totalChunks, 0.0, 1.0);
            int filledBars = (int)(progress * width);
            int emptyBars = width - filledBars;
            string bar = new string('#', filledBars) + new string('-', emptyBars);
            return $"[{bar}] {progress:P0}";
        }
    }
}
