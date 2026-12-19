using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Agent.Tests.TestClasses
{
    internal sealed class TestMessageManager : IMessageManager
    {
        private readonly object _responsesLock = new();
        public List<string> taskResponses { get; } = new();
        public List<InteractMessage> interactMessages { get; } = new();
        public ConcurrentDictionary<string, ServerJob> activeJobs { get; } = new();
        public AutoResetEvent hasResponse { get; } = new(false);

        public void AddDatagram(DatagramSource source, ServerDatagram dg)
        {
            hasResponse.Set();
        }

        public void AddDelegateMessage(DelegateMessage dm)
        {
            hasResponse.Set();
        }

        public void AddInteractMessage(InteractMessage im)
        {
            lock (_responsesLock)
            {
                interactMessages.Add(im);
            }

            hasResponse.Set();
        }

        public void AddJob(ServerJob job)
        {
            activeJobs[job.task.id] = job;
        }

        public void AddKeystroke(string window_title, string task_id, string key)
        {
            hasResponse.Set();
        }

        public void AddTaskResponse(ITaskResponse res)
        {
            ArgumentNullException.ThrowIfNull(res);
            if (res.completed && !string.IsNullOrEmpty(res.task_id))
            {
                CompleteJob(res.task_id);
            }

            AddTaskResponse(res.ToJson());
        }

        public void AddTaskResponse(string res)
        {
            lock (_responsesLock)
            {
                taskResponses.Add(res);
            }

            hasResponse.Set();
        }

        public bool CaptureStdOut(string task_id) => true;

        public void CompleteJob(string task_id)
        {
            if (!string.IsNullOrEmpty(task_id))
            {
                activeJobs.TryRemove(task_id, out _);
            }
        }

        public string GetAgentResponseString() => string.Empty;

        public Dictionary<string, ServerJob> GetJobs() =>
            activeJobs.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        public Task<string> GetStdOut() => Task.FromResult(string.Empty);

        public bool HasResponses()
        {
            lock (_responsesLock)
            {
                return taskResponses.Count > 0;
            }
        }

        public bool ReleaseStdOut() => true;

        public bool StdIsBusy() => false;

        public bool TryGetJob(string task_id, out ServerJob job)
        {
            if (string.IsNullOrEmpty(task_id))
            {
                job = default!;
                return false;
            }

            return activeJobs.TryGetValue(task_id, out job!);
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

            AddTaskResponse(new TaskResponse
            {
                user_output = output ?? string.Empty,
                completed = completed,
                status = status,
                task_id = task_id
            }.ToJson());
        }

        public void Write(string? output, string task_id, bool completed)
        {
            Write(output, task_id, completed, string.Empty);
        }

        public void WriteLine(string? output, string task_id, bool completed, string status)
        {
            if (string.IsNullOrEmpty(task_id))
            {
                return;
            }

            if (completed)
            {
                CompleteJob(task_id);
            }

            AddTaskResponse(new TaskResponse
            {
                user_output = output ?? string.Empty,
                completed = completed,
                status = status,
                task_id = task_id
            }.ToJson());
        }

        public void WriteLine(string? output, string task_id, bool completed)
        {
            WriteLine(output, task_id, completed, string.Empty);
        }

        public void WriteRawJson(string task_id, string json, bool completed = true, string status = "")
        {
            AddTaskResponse(new TaskResponse
            {
                task_id = task_id,
                user_output = json ?? string.Empty,
                completed = completed,
                status = status,
            }.ToJson());
            if (completed && !string.IsNullOrEmpty(task_id))
            {
                CompleteJob(task_id);
            }
        }

        public void WriteJson<T>(string task_id, T payload, JsonTypeInfo<T> typeInfo, bool completed = true, string status = "")
        {
            ArgumentNullException.ThrowIfNull(typeInfo);
            WriteRawJson(task_id, JsonSerializer.Serialize(payload, typeInfo), completed, status);
        }

        public void WriteRawNdJson(string task_id, string jsonLine, bool completed = false, string status = "")
        {
            if (string.IsNullOrWhiteSpace(jsonLine))
            {
                return;
            }

            string normalized = jsonLine.TrimEnd('\r', '\n')
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
            Write(normalized + "\n", task_id, completed, status);
        }

        public void WriteNdJson<T>(string task_id, T record, JsonTypeInfo<T> typeInfo, bool completed = false, string status = "")
        {
            ArgumentNullException.ThrowIfNull(typeInfo);
            WriteRawNdJson(task_id, JsonSerializer.Serialize(record, typeInfo), completed, status);
        }

        public void WriteComplete(string task_id, string status = "")
        {
            Write(string.Empty, task_id, true, status);
        }

        public void WriteError(string task_id, string error, string? code = null, bool completed = true)
        {
            string json = JsonSerializer.Serialize(
                new ErrorOutput { Error = error ?? string.Empty, Code = code },
                StructuredOutputJsonContext.Default.ErrorOutput);
            WriteRawJson(task_id, json, completed, "error");
        }

        public void WriteNdJsonError(string task_id, string error, string? code = null, bool completed = true)
        {
            string json = JsonSerializer.Serialize(
                new ErrorOutput { Error = error ?? string.Empty, Code = code },
                StructuredOutputJsonContext.Default.ErrorOutput);
            WriteRawNdJson(task_id, json, completed, "error");
        }

        public string GetAllUserOutput()
        {
            var sb = new StringBuilder();
            lock (_responsesLock)
            {
                foreach (string raw in taskResponses)
                {
                    TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(raw);
                    if (!string.IsNullOrEmpty(parsed?.user_output))
                    {
                        sb.Append(parsed.user_output);
                    }
                }
            }

            return sb.ToString();
        }

        public List<JsonDocument> GetNdJsonDocuments()
        {
            string combined = GetAllUserOutput();
            var docs = new List<JsonDocument>();
            foreach (string line in combined.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    docs.Add(JsonDocument.Parse(trimmed));
                }
            }

            return docs;
        }

        public string GetRecentOutput()
        {
            lock (_responsesLock)
            {
                if (taskResponses.Count == 0)
                {
                    throw new InvalidOperationException("No task responses have been recorded.");
                }

                return taskResponses[^1];
            }
        }
    }
}
