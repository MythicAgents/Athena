using Agent.Models;
using System.Buffers;

namespace Agent.Managers
{
    internal readonly struct DetachedDatagram
    {
        public int ServerId { get; }
        public byte[]? Buffer { get; }
        public int Offset { get; }
        public int Count { get; }
        public bool Exit { get; }

        public DetachedDatagram(int serverId, byte[]? buffer, int offset, int count, bool exit)
        {
            ServerId = serverId;
            Buffer = buffer;
            Offset = offset;
            Count = count;
            Exit = exit;
        }

        /// <summary>
        /// Base64-encodes the payload and returns the pooled array to ArrayPool.
        /// Intended to run OUTSIDE locks.
        /// </summary>
        public ServerDatagram EncodeAndRelease()
        {
            try
            {
                string encoded = Buffer is not null && Count > 0
                    ? Convert.ToBase64String(Buffer, Offset, Count)
                    : string.Empty;
                return new ServerDatagram(ServerId, encoded, Exit);
            }
            finally
            {
                Release();
            }
        }

        public void Release()
        {
            if (Buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(Buffer);
            }
        }
    }

    /// <summary>
    /// ArrayPool-backed geometric byte writer for O(1) amortized outbound datagram coalescing.
    /// Tracks a read offset so partial drains avoid shifting remaining bytes.
    /// </summary>
    internal sealed class PooledDatagramBuffer : IDisposable
    {
        private const int InitialCapacity = 4096;

        private byte[]? _buffer;
        private int _offset;
        private int _count;

        public int Count => _count;
        public bool Exit { get; private set; }

        public int Append(ReadOnlySpan<byte> data, bool exit)
        {
            Exit |= exit;
            if (data.IsEmpty)
            {
                return 0;
            }

            EnsureCapacity(data.Length);
            data.CopyTo(_buffer.AsSpan(_offset + _count));
            _count += data.Length;
            return data.Length;
        }

        public DetachedDatagram DetachAll(int serverId)
        {
            var detached = new DetachedDatagram(serverId, _buffer, _offset, _count, Exit);
            _buffer = null;
            _offset = 0;
            _count = 0;
            Exit = false;
            return detached;
        }

        public DetachedDatagram TakeChunk(int serverId, int chunkSize)
        {
            byte[] chunkBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            _buffer.AsSpan(_offset, chunkSize).CopyTo(chunkBuffer);

            _offset += chunkSize;
            _count -= chunkSize;
            if (_count == 0)
            {
                _offset = 0;
            }

            // Keep Exit attached to the remaining tail bytes so exit is never delivered early.
            return new DetachedDatagram(serverId, chunkBuffer, 0, chunkSize, exit: false);
        }

        public void Dispose()
        {
            if (_buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = null;
                _offset = 0;
                _count = 0;
                Exit = false;
            }
        }

        private void EnsureCapacity(int additionalBytes)
        {
            if (_buffer is null)
            {
                _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(InitialCapacity, additionalBytes));
                _offset = 0;
                return;
            }

            if (_offset + _count + additionalBytes <= _buffer.Length)
            {
                return;
            }

            int required = checked(_count + additionalBytes);
            if (required <= _buffer.Length)
            {
                _buffer.AsSpan(_offset, _count).CopyTo(_buffer.AsSpan(0, _count));
                _offset = 0;
                return;
            }

            int nextSize = (int)Math.Min(Math.Max((long)_buffer.Length * 2, required), Array.MaxLength);
            byte[] nextBuffer = ArrayPool<byte>.Shared.Rent(nextSize);
            if (_count > 0)
            {
                _buffer.AsSpan(_offset, _count).CopyTo(nextBuffer);
            }

            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = nextBuffer;
            _offset = 0;
        }
    }

    /// <summary>
    /// Round-robin fair per-connection buffer map. Must be accessed under ProxyDatagramQueue's lock.
    /// </summary>
    internal sealed class DatagramBufferMap : IDisposable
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
                if (remainingBudget <= 0)
                {
                    break;
                }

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
                break;
            }

            return drainedBytes;
        }

        public void Dispose()
        {
            foreach (PooledDatagramBuffer buffer in _buffers.Values)
            {
                buffer.Dispose();
            }

            _buffers.Clear();
            _order.Clear();
        }
    }
}
