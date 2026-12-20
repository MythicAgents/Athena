using Agent.Models;
using System.Text;

namespace Agent.Managers
{
    /// <summary>
    /// Coalesces per-task outbound responses using StringBuilder to avoid O(N^2) string copies,
    /// while preserving FIFO ordering when standalone JSON or specialized ITaskResponse messages arrive.
    /// </summary>
    internal sealed class TaskResponseBuffer
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, PendingTaskResponse> _pending = new();
        private readonly List<string> _rawResponses = new();

        public bool HasPending
        {
            get
            {
                lock (_lock)
                {
                    return _pending.Count > 0 || _rawResponses.Count > 0;
                }
            }
        }

        public void Write(string taskId, string? output, bool completed, string status)
        {
            lock (_lock)
            {
                PendingTaskResponse entry = GetOrCreateLocked(taskId, status);
                entry.AppendDirect(output, completed, status);
            }
        }

        public void AddTaskResponse(TaskResponse response)
        {
            if (string.IsNullOrEmpty(response.task_id))
            {
                AddRaw(response.ToJson());
                return;
            }

            lock (_lock)
            {
                PendingTaskResponse entry = GetOrCreateLocked(response.task_id, response.status);
                entry.MergeTaskResponse(response);
            }
        }

        public void AddNonCoalesced(string? taskId, string serializedPayload)
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(taskId) && _pending.Remove(taskId, out PendingTaskResponse? existing))
                {
                    _rawResponses.Add(existing.ToTaskResponse().ToJson());
                }

                _rawResponses.Add(serializedPayload);
            }
        }

        public void AddRaw(string serializedPayload)
        {
            lock (_lock)
            {
                _rawResponses.Add(serializedPayload);
            }
        }

        public List<string> Drain()
        {
            List<string> results;
            List<PendingTaskResponse>? pendingSnapshot = null;

            lock (_lock)
            {
                results = new List<string>(_rawResponses.Count + _pending.Count);
                if (_rawResponses.Count > 0)
                {
                    results.AddRange(_rawResponses);
                    _rawResponses.Clear();
                }

                if (_pending.Count > 0)
                {
                    pendingSnapshot = [.. _pending.Values];
                    _pending.Clear();
                }
            }

            if (pendingSnapshot is not null)
            {
                foreach (PendingTaskResponse entry in pendingSnapshot)
                {
                    results.Add(entry.ToTaskResponse().ToJson());
                }
            }

            return results;
        }

        private PendingTaskResponse GetOrCreateLocked(string taskId, string? initialStatus)
        {
            if (!_pending.TryGetValue(taskId, out PendingTaskResponse? entry))
            {
                entry = new PendingTaskResponse(taskId, initialStatus);
                _pending[taskId] = entry;
            }

            return entry;
        }

        private sealed class PendingTaskResponse
        {
            private readonly string _taskId;
            private StringBuilder? _output;
            private Dictionary<string, StringBuilder>? _processResponse;
            private string? _status;
            private string? _fileId;
            private bool _completed;

            public PendingTaskResponse(string taskId, string? initialStatus)
            {
                _taskId = taskId;
                _status = initialStatus;
            }

            public void AppendDirect(string? output, bool completed, string? status)
            {
                if (output is not null)
                {
                    _output ??= new StringBuilder();
                    _output.Append(output);
                }

                _completed |= completed;
                if (!string.IsNullOrEmpty(status))
                {
                    _status = status;
                }
            }

            public void MergeTaskResponse(TaskResponse response)
            {
                if (response.user_output is not null)
                {
                    _output ??= new StringBuilder();
                    if (response.user_output.Length > 0)
                    {
                        if (_output.Length > 0)
                        {
                            _output.Append(Environment.NewLine);
                        }
                        _output.Append(response.user_output);
                    }
                }

                _completed |= response.completed;
                if (!string.IsNullOrEmpty(response.status))
                {
                    _status = response.status;
                }

                if (!string.IsNullOrEmpty(response.file_id))
                {
                    _fileId = response.file_id;
                }

                if (response.process_response is not { Count: > 0 })
                {
                    return;
                }

                _processResponse ??= new Dictionary<string, StringBuilder>();
                foreach (var kvp in response.process_response)
                {
                    if (_processResponse.TryGetValue(kvp.Key, out StringBuilder? existing))
                    {
                        existing.Append(Environment.NewLine).Append(kvp.Value);
                    }
                    else
                    {
                        _processResponse[kvp.Key] = new StringBuilder(kvp.Value);
                    }
                }
            }

            public TaskResponse ToTaskResponse()
            {
                Dictionary<string, string>? processResponse = null;
                if (_processResponse is { Count: > 0 })
                {
                    processResponse = new Dictionary<string, string>(_processResponse.Count);
                    foreach (var kvp in _processResponse)
                    {
                        processResponse[kvp.Key] = kvp.Value.ToString();
                    }
                }

                return new TaskResponse
                {
                    task_id = _taskId,
                    user_output = _output?.ToString()!,
                    completed = _completed,
                    status = _status!,
                    file_id = _fileId!,
                    process_response = processResponse!,
                };
            }
        }
    }
}
