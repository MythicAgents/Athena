using Agent.Models;
using Agent.Utilities;

namespace Agent.Managers
{
    internal sealed class ProxyDatagramQueue : IDisposable
    {
        private readonly DatagramBufferMap _socksOut = new();
        private readonly DatagramBufferMap _rpfwdOut = new();
        private readonly object _lock = new();

        private long _totalBufferedBytes;
        private long _lastActivityTicks;
        private bool _drainRpfwdFirst;
        private int _maxBufferedBytesPerConnection = MessageManager.DefaultMaxBufferedBytesPerConnection;
        private long _maxTotalBufferedBytes = MessageManager.DefaultMaxTotalBufferedBytes;
        private int _maxDrainBytes = MessageManager.DefaultMaxDrainBytes;
        private TaskCompletionSource<bool> _backpressureSignal = CreateSignal();

        public int MaxBufferedBytesPerConnection
        {
            get => Volatile.Read(ref _maxBufferedBytesPerConnection);
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
                Volatile.Write(ref _maxBufferedBytesPerConnection, value);
            }
        }

        public long MaxTotalBufferedBytes
        {
            get => Volatile.Read(ref _maxTotalBufferedBytes);
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
                Volatile.Write(ref _maxTotalBufferedBytes, value);
            }
        }

        public int MaxDrainBytes
        {
            get => Volatile.Read(ref _maxDrainBytes);
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
                Volatile.Write(ref _maxDrainBytes, value);
            }
        }

        public bool Add(DatagramSource source, ServerDatagram dg)
        {
            if (dg.bdata is { Length: > 0 })
            {
                return Add(source, dg.server_id, dg.bdata.AsSpan(), dg.exit);
            }

            if (!string.IsNullOrEmpty(dg.data))
            {
                byte[] decoded = Misc.Base64DecodeToByteArray(dg.data);
                return Add(source, dg.server_id, decoded.AsSpan(), dg.exit);
            }

            return Add(source, dg.server_id, ReadOnlySpan<byte>.Empty, dg.exit);
        }

        public bool Add(DatagramSource source, int serverId, ReadOnlySpan<byte> data, bool exit)
        {
            DatagramBufferMap? map = GetMap(source);
            if (map is null)
            {
                return false;
            }

            lock (_lock)
            {
                _totalBufferedBytes += map.Append(serverId, data, exit);
            }

            NotifyActivity();
            return true;
        }

        public ValueTask WaitForBackpressureAsync(DatagramSource source, int serverId, CancellationToken cancellationToken)
        {
            DatagramBufferMap? map = GetMap(source);
            if (map is null)
            {
                return ValueTask.CompletedTask;
            }

            Task? waitTask = null;
            lock (_lock)
            {
                if (IsBackpressuredLocked(map, serverId))
                {
                    waitTask = _backpressureSignal.Task;
                }
            }

            return waitTask is null
                ? ValueTask.CompletedTask
                : WaitForBackpressureSlowAsync(map, serverId, waitTask, cancellationToken);
        }

        public bool HasPending()
        {
            lock (_lock)
            {
                return !_socksOut.IsEmpty || !_rpfwdOut.IsEmpty;
            }
        }

        public bool HasActiveTraffic(int idleWindowMs)
        {
            if (HasPending())
            {
                return true;
            }

            long lastTicks = Volatile.Read(ref _lastActivityTicks);
            return lastTicks != 0 && (Environment.TickCount64 - lastTicks) < idleWindowMs;
        }

        public void NotifyActivity()
        {
            Volatile.Write(ref _lastActivityTicks, Environment.TickCount64);
        }

        public (List<ServerDatagram>? Socks, List<ServerDatagram>? Rpfwd) Drain()
        {
            List<DetachedDatagram>? detachedSocks;
            List<DetachedDatagram>? detachedRpfwd;
            TaskCompletionSource<bool>? signalToRelease = null;

            lock (_lock)
            {
                int remainingBudget = MaxDrainBytes;
                int drainedBytes = 0;

                if (_drainRpfwdFirst)
                {
                    detachedRpfwd = DrainMap(_rpfwdOut, ref remainingBudget, ref drainedBytes);
                    detachedSocks = DrainMap(_socksOut, ref remainingBudget, ref drainedBytes);
                }
                else
                {
                    detachedSocks = DrainMap(_socksOut, ref remainingBudget, ref drainedBytes);
                    detachedRpfwd = DrainMap(_rpfwdOut, ref remainingBudget, ref drainedBytes);
                }

                _drainRpfwdFirst = !_drainRpfwdFirst;

                if (drainedBytes > 0)
                {
                    _totalBufferedBytes -= drainedBytes;
                    signalToRelease = _backpressureSignal;
                    _backpressureSignal = CreateSignal();
                }
            }

            signalToRelease?.TrySetResult(true);

            // Base64 encoding and ArrayPool returns happen strictly outside the lock.
            return (EncodeAndReleaseAll(detachedSocks), EncodeAndReleaseAll(detachedRpfwd));
        }

        public void Dispose()
        {
            TaskCompletionSource<bool> signalToRelease;
            lock (_lock)
            {
                _socksOut.Dispose();
                _rpfwdOut.Dispose();
                _totalBufferedBytes = 0;
                signalToRelease = _backpressureSignal;
                _backpressureSignal = CreateSignal();
            }

            signalToRelease.TrySetResult(true);
        }

        private static List<DetachedDatagram>? DrainMap(
            DatagramBufferMap map,
            ref int remainingBudget,
            ref int drainedBytes)
        {
            if (map.IsEmpty || remainingBudget <= 0)
            {
                return null;
            }

            var detached = new List<DetachedDatagram>();
            drainedBytes += map.Drain(ref remainingBudget, detached);
            return detached.Count > 0 ? detached : null;
        }

        private static List<ServerDatagram>? EncodeAndReleaseAll(List<DetachedDatagram>? items)
        {
            if (items is null || items.Count == 0)
            {
                return null;
            }

            var result = new List<ServerDatagram>(items.Count);
            foreach (DetachedDatagram item in items)
            {
                result.Add(item.EncodeAndRelease());
            }

            return result;
        }

        private async ValueTask WaitForBackpressureSlowAsync(
            DatagramBufferMap map,
            int serverId,
            Task initialWaitTask,
            CancellationToken cancellationToken)
        {
            Task currentWait = initialWaitTask;
            while (true)
            {
                await currentWait.WaitAsync(cancellationToken).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!IsBackpressuredLocked(map, serverId))
                    {
                        return;
                    }

                    currentWait = _backpressureSignal.Task;
                }
            }
        }

        private bool IsBackpressuredLocked(DatagramBufferMap map, int serverId)
        {
            return _totalBufferedBytes >= MaxTotalBufferedBytes
                || map.GetBufferedBytes(serverId) >= MaxBufferedBytesPerConnection;
        }

        private DatagramBufferMap? GetMap(DatagramSource source)
        {
            return source switch
            {
                DatagramSource.Socks5 => _socksOut,
                DatagramSource.RPortFwd => _rpfwdOut,
                _ => null
            };
        }

        private static TaskCompletionSource<bool> CreateSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
