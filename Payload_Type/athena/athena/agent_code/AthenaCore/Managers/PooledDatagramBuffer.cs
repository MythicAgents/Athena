using Agent.Models;
using System.Buffers;

namespace Agent.Managers
{
    internal readonly struct DetachedDatagram
    {
        public int ServerId { get; }
        public byte[]? Buffer { get; }
        public int Count { get; }
        public bool Exit { get; }

        public DetachedDatagram(int serverId, byte[]? buffer, int count, bool exit)
        {
            ServerId = serverId;
            Buffer = buffer;
            Count = count;
            Exit = exit;
        }

        /// <summary>
        /// Base64-encodes the payload and returns the pooled array to ArrayPool.
        /// Intended to run OUTSIDE locks.
        /// </summary>
        public ServerDatagram EncodeAndRelease()
        {
            byte[]? buffer = Buffer;
            try
            {
                string encoded = buffer is not null && Count > 0
                    ? Convert.ToBase64String(buffer, 0, Count)
                    : string.Empty;
                return new ServerDatagram(ServerId, encoded, Exit);
            }
            finally
            {
                if (buffer is not null)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }

    /// <summary>
    /// ArrayPool-backed geometric byte writer for O(1) amortized outbound datagram coalescing.
    /// </summary>
    internal sealed class PooledDatagramBuffer : IDisposable
    {
        private const int InitialCapacity = 4096;

        private byte[]? _buffer;
        public int Count { get; private set; }
        public bool Exit { get; private set; }

        public int Append(ReadOnlySpan<byte> data, bool exit)
        {
            Exit |= exit;
            if (data.IsEmpty)
            {
                return 0;
            }

            EnsureCapacity(Count + data.Length);
            data.CopyTo(_buffer.AsSpan(Count));
            Count += data.Length;
            return data.Length;
        }

        public DetachedDatagram DetachAll(int serverId)
        {
            var detached = new DetachedDatagram(serverId, _buffer, Count, Exit);
            _buffer = null;
            Count = 0;
            Exit = false;
            return detached;
        }

        public DetachedDatagram TakeChunk(int serverId, int chunkSize)
        {
            byte[] chunkBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            _buffer.AsSpan(0, chunkSize).CopyTo(chunkBuffer);

            int remaining = Count - chunkSize;
            if (remaining > 0)
            {
                _buffer.AsSpan(chunkSize, remaining).CopyTo(_buffer.AsSpan(0, remaining));
            }

            Count = remaining;
            // Keep Exit attached to the remaining tail bytes so exit is never delivered early.
            return new DetachedDatagram(serverId, chunkBuffer, chunkSize, exit: false);
        }

        public void Dispose()
        {
            if (_buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null;
                Count = 0;
            }
        }

        private void EnsureCapacity(int required)
        {
            if (_buffer is null)
            {
                _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(InitialCapacity, required));
                return;
            }

            if (required <= _buffer.Length)
            {
                return;
            }

            int nextSize = Math.Max(_buffer.Length * 2, required);
            byte[] nextBuffer = ArrayPool<byte>.Shared.Rent(nextSize);
            if (Count > 0)
            {
                _buffer.AsSpan(0, Count).CopyTo(nextBuffer);
            }

            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = nextBuffer;
        }
    }

    /// <summary>
    /// Round-robin fair per-connection buffer map. Must be accessed under MessageManager's datagram lock.
    /// </summary>
    internal sealed class DatagramBufferMap
    {
        private readonly Dictionary<int, PooledDatagramBuffer> _buffers = new();
        private readonly Queue<int> _order = new();

        public bool IsEmpty => _buffers.Count == 0;

        public int Append(int serverId, ReadOnlySpan<byte> data, bool exit)
        {
            if (!_buffers.TryGetValue(serverId, out PooledDatagramBuffer? buffer))
            {
                buffer = new PooledDatagramBuffer();
                _buffers[serverId] = buffer;
                _order.Enqueue(serverId);
            }

            return buffer.Append(data, exit);
        }

        public int GetBufferedBytes(int serverId)
        {
            return _buffers.TryGetValue(serverId, out PooledDatagramBuffer? buffer) ? buffer.Count : 0;
        }

        public int Drain(ref int remainingBudget, List<DetachedDatagram> destination)
        {
            int drainedBytes = 0;
            int pendingCount = _order.Count;

            for (int i = 0; i < pendingCount; i++)
            {
                int serverId = _order.Dequeue();
                if (!_buffers.TryGetValue(serverId, out PooledDatagramBuffer? buffer))
                {
                    continue;
                }

                if (buffer.Count == 0)
                {
                    _buffers.Remove(serverId);
                    destination.Add(buffer.DetachAll(serverId));
                    continue;
                }

                if (remainingBudget <= 0)
                {
                    _order.Enqueue(serverId);
                    continue;
                }

                if (buffer.Count <= remainingBudget)
                {
                    int count = buffer.Count;
                    _buffers.Remove(serverId);
                    destination.Add(buffer.DetachAll(serverId));
                    remainingBudget -= count;
                    drainedBytes += count;
                    continue;
                }

                int take = remainingBudget;
                destination.Add(buffer.TakeChunk(serverId, take));
                remainingBudget = 0;
                drainedBytes += take;
                _order.Enqueue(serverId);
            }

            return drainedBytes;
        }
    }
}
