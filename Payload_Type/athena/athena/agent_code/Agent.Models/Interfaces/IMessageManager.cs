using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Agent.Models;

namespace Agent.Interfaces
{
    public interface IMessageManager
    {
        public abstract void AddTaskResponse(ITaskResponse response);
        public abstract void AddTaskResponse(string res);
        public abstract void AddDelegateMessage(DelegateMessage dm);
        public abstract void AddInteractMessage(InteractMessage im);
        public abstract void AddDatagram(DatagramSource source, ServerDatagram dg);
        public void AddDatagram(DatagramSource source, int serverId, ReadOnlySpan<byte> data, bool exit)
        {
            AddDatagram(source, new ServerDatagram(serverId, data.IsEmpty ? Array.Empty<byte>() : data.ToArray(), exit));
        }
        public ValueTask WaitForBackpressureAsync(DatagramSource source, int serverId, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }
        public Task WaitForResponsesAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return timeout <= TimeSpan.Zero || HasResponses()
                ? Task.CompletedTask
                : Task.Delay(timeout, cancellationToken);
        }
        public Task WaitForProxyDataAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return timeout <= TimeSpan.Zero
                ? Task.CompletedTask
                : Task.Delay(timeout, cancellationToken);
        }
        public bool HasActiveProxyTraffic(int idleWindowMs = 5000) => false;
        public void NotifyProxyActivity() { }
        public abstract void Write(string? output, string task_id, bool completed, string status);
        public abstract void Write(string? output, string task_id, bool completed);
        public abstract void WriteLine(string? output, string task_id, bool completed, string status);
        public abstract void WriteLine(string? output, string task_id, bool completed);

        /// <summary>
        /// Emits a standalone JSON document into <c>user_output</c> without string-coalescing it
        /// with any other response for the same task.
        /// </summary>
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

        /// <summary>
        /// Serializes <paramref name="payload"/> using a source-generated <see cref="JsonTypeInfo{T}"/>
        /// and emits it as a standalone JSON <c>user_output</c>.
        /// </summary>
        public void WriteJson<T>(string task_id, T payload, JsonTypeInfo<T> typeInfo, bool completed = true, string status = "")
        {
            ArgumentNullException.ThrowIfNull(typeInfo);
            WriteRawJson(task_id, JsonSerializer.Serialize(payload, typeInfo), completed, status);
        }

        /// <summary>
        /// Emits a single NDJSON line (compact JSON terminated with <c>\n</c>) for streaming commands.
        /// Multiple lines coalesce cleanly before check-in without extra separators.
        /// </summary>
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
            if (completed && !string.IsNullOrEmpty(task_id))
            {
                CompleteJob(task_id);
            }
        }

        /// <summary>
        /// Serializes <paramref name="record"/> as a single NDJSON line terminated with <c>\n</c>.
        /// </summary>
        public void WriteNdJson<T>(string task_id, T record, JsonTypeInfo<T> typeInfo, bool completed = false, string status = "")
        {
            ArgumentNullException.ThrowIfNull(typeInfo);
            WriteRawNdJson(task_id, JsonSerializer.Serialize(record, typeInfo), completed, status);
        }

        /// <summary>
        /// Marks a streaming/NDJSON task completed without appending prose to <c>user_output</c>.
        /// </summary>
        public void WriteComplete(string task_id, string status = "")
        {
            Write(string.Empty, task_id, true, status);
            if (!string.IsNullOrEmpty(task_id))
            {
                CompleteJob(task_id);
            }
        }

        /// <summary>
        /// Emits a structured <see cref="ErrorOutput"/> JSON payload with <c>status = "error"</c>.
        /// </summary>
        public void WriteError(string task_id, string error, string? code = null, bool completed = true)
        {
            string json = JsonSerializer.Serialize(
                new ErrorOutput { Error = error ?? string.Empty, Code = code },
                StructuredOutputJsonContext.Default.ErrorOutput);
            WriteRawJson(task_id, json, completed, "error");
        }

        /// <summary>
        /// Emits a structured <see cref="ErrorOutput"/> as a single NDJSON line with <c>status = "error"</c>.
        /// </summary>
        public void WriteNdJsonError(string task_id, string error, string? code = null, bool completed = true)
        {
            string json = JsonSerializer.Serialize(
                new ErrorOutput { Error = error ?? string.Empty, Code = code },
                StructuredOutputJsonContext.Default.ErrorOutput);
            WriteRawNdJson(task_id, json, completed, "error");
        }

        public abstract void AddKeystroke(string window_title, string task_id, string key);
        public abstract void AddJob(ServerJob job);
        public abstract Dictionary<string, ServerJob> GetJobs();
        public abstract bool TryGetJob(string task_id, out ServerJob job);
        public abstract void CompleteJob(string task_id);
        public abstract string GetAgentResponseString();
        public abstract bool HasResponses();
        public abstract bool CaptureStdOut(string task_id);
        public abstract bool ReleaseStdOut();
        public abstract bool StdIsBusy();
        public abstract Task<string> GetStdOut();
    }
}
