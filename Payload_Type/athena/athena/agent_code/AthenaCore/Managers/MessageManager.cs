using Agent.Interfaces;
using Agent.Models;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Agent.Managers
{
    public class MessageManager : IMessageManager, IDisposable
    {
        public const int DefaultMaxBufferedBytesPerConnection = 2 * 1024 * 1024;
        public const long DefaultMaxTotalBufferedBytes = 16 * 1024 * 1024;
        public const int DefaultMaxDrainBytes = 1_572_864;

        private readonly TaskResponseBuffer _responses = new();
        private readonly KeylogBuffer _keylogs = new();
        private readonly ProxyDatagramQueue _proxyQueue = new();
        private readonly AsyncPulseSignal _responseSignal = new();
        private readonly AsyncPulseSignal _proxySignal = new();
        private readonly ConcurrentQueue<InteractMessage> _interactiveOut = new();
        private readonly ConcurrentQueue<DelegateMessage> _delegateMessages = new();
        private readonly ConcurrentDictionary<string, ServerJob> _activeJobs = new();

        private readonly object _stdOutLock = new();
        private bool _stdOutCaptured;
        private TextWriter? _origStdOut;
        private int _wakeupPending;
        private readonly object _outboundPayloadLock = new();
        private string? _pendingOutboundPayload;

        public int MaxBufferedBytesPerConnection
        {
            get => _proxyQueue.MaxBufferedBytesPerConnection;
            set => _proxyQueue.MaxBufferedBytesPerConnection = value;
        }

        public long MaxTotalBufferedBytes
        {
            get => _proxyQueue.MaxTotalBufferedBytes;
            set => _proxyQueue.MaxTotalBufferedBytes = value;
        }

        public int MaxDrainBytes
        {
            get => _proxyQueue.MaxDrainBytes;
            set => _proxyQueue.MaxDrainBytes = value;
        }

        public MessageManager(ILogger? logger = null)
        {
        }

        public void AddKeystroke(string window_title, string task_id, string key)
        {
            if (_keylogs.Add(window_title, task_id, key))
            {
                _responseSignal.Pulse();
            }
        }

        public void AddDelegateMessage(DelegateMessage dm)
        {
            _delegateMessages.Enqueue(dm);
            _responseSignal.Pulse();
        }

        public void AddInteractMessage(InteractMessage im)
        {
            _interactiveOut.Enqueue(im);
            _responseSignal.Pulse();
        }

        public void AddDatagram(DatagramSource source, ServerDatagram dg)
        {
            if (_proxyQueue.Add(source, dg))
            {
                _proxySignal.Pulse();
                _responseSignal.Pulse();
            }
        }

        public void AddDatagram(DatagramSource source, int serverId, ReadOnlySpan<byte> data, bool exit)
        {
            if (_proxyQueue.Add(source, serverId, data, exit))
            {
                _proxySignal.Pulse();
                _responseSignal.Pulse();
            }
        }

        public ValueTask WaitForBackpressureAsync(DatagramSource source, int serverId, CancellationToken cancellationToken)
        {
            return _proxyQueue.WaitForBackpressureAsync(source, serverId, cancellationToken);
        }

        public Task WaitForResponsesAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            // Predicated solely on HasResponses(): RequestWakeup pulses the signal so a
            // sleeping beacon wakes once, but a latched _wakeupPending here would make
            // WaitForResponsesAsync return synchronously while GetAgentResponseString()
            // (which only runs when responses exist) never consumes it, spinning the
            // duplex beacon loops at 100% CPU.
            return _responseSignal.WaitAsync(timeout, HasResponses, cancellationToken);
        }

        public Task WaitForProxyDataAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            // The wakeup flag is consumed atomically here so a requested wakeup wakes
            // exactly one proxy-data wait instead of latching forever.
            return _proxySignal.WaitAsync(
                timeout,
                () => _proxyQueue.HasPending() || Interlocked.Exchange(ref _wakeupPending, 0) != 0,
                cancellationToken);
        }

        public void RequestWakeup()
        {
            Interlocked.Exchange(ref _wakeupPending, 1);
            _responseSignal.Pulse();
            _proxySignal.Pulse();
        }

        public bool HasActiveProxyTraffic(int idleWindowMs = 5000)
        {
            return _proxyQueue.HasActiveTraffic(idleWindowMs);
        }

        public void NotifyProxyActivity()
        {
            _proxyQueue.NotifyActivity();
            _proxySignal.Pulse();
        }

        public void AddTaskResponse(ITaskResponse res)
        {
            if (res.completed && !string.IsNullOrEmpty(res.task_id))
            {
                CompleteJob(res.task_id);
            }

            if (res.GetType() == typeof(TaskResponse))
            {
                _responses.AddTaskResponse((TaskResponse)res);
            }
            else
            {
                _responses.AddNonCoalesced(res.task_id, res.ToJson());
            }

            _responseSignal.Pulse();
        }

        public void AddTaskResponse(string res)
        {
            if (string.IsNullOrWhiteSpace(res))
            {
                return;
            }

            _responses.AddRaw(res);
            _responseSignal.Pulse();
        }

        public List<string> GetTaskResponses()
        {
            List<string> results = _responses.Drain();
            _keylogs.DrainTo(results);
            return results;
        }

        public void Write(string? output, string task_id, bool completed, string status)
        {
            if (string.IsNullOrEmpty(task_id))
            {
                return;
            }

            if (completed)
            {
                CompleteJob(task_id);
            }

            _responses.Write(task_id, output, completed, status);
            _responseSignal.Pulse();
        }

        public void WriteRawJson(string task_id, string json, bool completed = true, string status = "") =>
            WriteRawJson(task_id, json, null, completed, status);

        public void WriteRawJson(string task_id, string json, Dictionary<string, string>? processResponse, bool completed = true, string status = "")
        {
            if (string.IsNullOrEmpty(task_id))
            {
                return;
            }

            if (completed)
            {
                CompleteJob(task_id);
            }

            string payload = new TaskResponse
            {
                task_id = task_id,
                user_output = json,
                completed = completed,
                status = status,
                process_response = processResponse!,
            }.ToJson();

            _responses.AddNonCoalesced(task_id, payload);
            _responseSignal.Pulse();
        }

        public void WriteRawNdJson(string task_id, string jsonLine, bool completed = false, string status = "")
        {
            if (string.IsNullOrEmpty(task_id) || string.IsNullOrWhiteSpace(jsonLine))
            {
                return;
            }

            Write(MessageManagerExtensions.NormalizeNdJsonLine(jsonLine) + "\n", task_id, completed, status);
        }

        public void WriteError(string task_id, string error, string? code = null, bool completed = true)
        {
            WriteRawJson(task_id, MessageManagerExtensions.SerializeError(error, code), completed, "error");
        }

        public void AddJob(ServerJob job)
        {
            if (!string.IsNullOrEmpty(job.task.id))
            {
                _activeJobs.TryAdd(job.task.id, job);
            }
        }

        public bool TryGetJob(string task_id, [NotNullWhen(true)] out ServerJob? job)
        {
            if (string.IsNullOrEmpty(task_id))
            {
                job = null;
                return false;
            }

            return _activeJobs.TryGetValue(task_id, out job);
        }

        public Dictionary<string, ServerJob> GetJobs() => new(_activeJobs);

        public void CompleteJob(string task_id)
        {
            if (!string.IsNullOrEmpty(task_id))
            {
                _activeJobs.TryRemove(task_id, out _);
            }
        }

        public string GetAgentResponseString()
        {
            List<DelegateMessage>? delegates = DrainQueue(_delegateMessages);
            List<InteractMessage>? interactive = DrainQueue(_interactiveOut);
            (List<ServerDatagram>? socks, List<ServerDatagram>? rpfwd) = _proxyQueue.Drain();

            var gt = new GetTasking
            {
                action = "get_tasking",
                tasking_size = -1,
                delegates = delegates,
                socks = socks,
                responses = GetTaskResponses(),
                rpfwd = rpfwd,
                interactive = interactive,
            };

            return JsonSerializer.Serialize(gt, GetTaskingJsonContext.Default.GetTasking);
        }

        public bool HasResponses()
        {
            return _responses.HasPending
                || !_delegateMessages.IsEmpty
                || _proxyQueue.HasPending()
                || !_interactiveOut.IsEmpty
                || _keylogs.HasPending;
        }

        public string? GetPendingOutboundPayload()
        {
            lock (_outboundPayloadLock)
            {
                return _pendingOutboundPayload;
            }
        }

        public void SetPendingOutboundPayload(string? payload)
        {
            lock (_outboundPayloadLock)
            {
                _pendingOutboundPayload = string.IsNullOrEmpty(payload) ? null : payload;
            }
        }

        public bool CaptureStdOut(string task_id)
        {
            lock (_stdOutLock)
            {
                if (_stdOutCaptured)
                {
                    return false;
                }

                _origStdOut = Console.Out;
                _stdOutCaptured = true;
                return true;
            }
        }

        public bool ReleaseStdOut()
        {
            lock (_stdOutLock)
            {
                if (_origStdOut is not null)
                {
                    Console.SetOut(_origStdOut);
                    _origStdOut = null;
                }

                _stdOutCaptured = false;
                return true;
            }
        }

        public bool StdIsBusy()
        {
            lock (_stdOutLock)
            {
                return _stdOutCaptured;
            }
        }

        public Task<string> GetStdOut() => Task.FromResult(string.Empty);

        public void Dispose()
        {
            Interlocked.Exchange(ref _wakeupPending, 0);
            _proxyQueue.Dispose();
            _responseSignal.Pulse();
            _proxySignal.Pulse();
        }

        private static List<T>? DrainQueue<T>(ConcurrentQueue<T> queue)
        {
            List<T>? items = null;
            while (queue.TryDequeue(out T? item))
            {
                items ??= new List<T>();
                items.Add(item);
            }

            return items;
        }
    }
}
