using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Agent.Models;

namespace Agent.Interfaces
{
    public interface IMessageManager
    {
        void AddTaskResponse(ITaskResponse response);
        void AddTaskResponse(string res);
        void AddDelegateMessage(DelegateMessage dm);
        void AddInteractMessage(InteractMessage im);
        void AddDatagram(DatagramSource source, ServerDatagram dg);

        void AddDatagram(DatagramSource source, int serverId, ReadOnlySpan<byte> data, bool exit)
        {
            AddDatagram(source, new ServerDatagram(serverId, data.IsEmpty ? Array.Empty<byte>() : data.ToArray(), exit));
        }

        ValueTask WaitForBackpressureAsync(DatagramSource source, int serverId, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        Task WaitForResponsesAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return timeout <= TimeSpan.Zero || HasResponses()
                ? Task.CompletedTask
                : Task.Delay(timeout, cancellationToken);
        }

        Task WaitForProxyDataAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            return timeout <= TimeSpan.Zero
                ? Task.CompletedTask
                : Task.Delay(timeout, cancellationToken);
        }

        bool HasActiveProxyTraffic(int idleWindowMs = 5000) => false;
        void NotifyProxyActivity() { }

        /// <summary>
        /// Requests an immediate communication check-in wakeup without enabling proxy burst polling.
        /// </summary>
        void RequestWakeup() { }

        void Write(string? output, string task_id, bool completed, string status);

        /// <summary>
        /// Emits a standalone JSON document into <c>user_output</c> without string-coalescing it
        /// with any other response for the same task.
        /// </summary>
        void WriteRawJson(string task_id, string json, bool completed = true, string status = "")
        {
            WriteRawJson(task_id, json, null, completed, status);
        }

        /// <summary>
        /// Emits a standalone JSON document into <c>user_output</c> with an optional
        /// <c>process_response</c> payload without coalescing with other responses.
        /// </summary>
        void WriteRawJson(string task_id, string json, Dictionary<string, string>? processResponse, bool completed = true, string status = "")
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
                task_id = task_id,
                user_output = json,
                completed = completed,
                status = status,
                process_response = processResponse!,
            }.ToJson());
        }

        /// <summary>
        /// Emits a single NDJSON line (compact JSON terminated with <c>\n</c>) for streaming commands.
        /// Multiple lines coalesce cleanly before check-in without extra separators.
        /// </summary>
        void WriteRawNdJson(string task_id, string jsonLine, bool completed = false, string status = "")
        {
            if (string.IsNullOrEmpty(task_id) || string.IsNullOrWhiteSpace(jsonLine))
            {
                return;
            }

            Write(MessageManagerExtensions.NormalizeNdJsonLine(jsonLine) + "\n", task_id, completed, status);
        }

        /// <summary>
        /// Emits a structured <see cref="ErrorOutput"/> JSON payload with <c>status = "error"</c>.
        /// </summary>
        void WriteError(string task_id, string error, string? code = null, bool completed = true)
        {
            WriteRawJson(task_id, MessageManagerExtensions.SerializeError(error, code), completed, "error");
        }

        void AddKeystroke(string window_title, string task_id, string key);
        void AddJob(ServerJob job);
        Dictionary<string, ServerJob> GetJobs();
        bool TryGetJob(string task_id, [NotNullWhen(true)] out ServerJob? job);
        void CompleteJob(string task_id);
        string GetAgentResponseString();
        bool HasResponses();

        /// <summary>
        /// Returns the unacknowledged outbound agent payload awaiting (re)send, if any.
        /// </summary>
        string? GetPendingOutboundPayload() => null;

        /// <summary>
        /// Tracks an unacknowledged outbound agent payload in a shared slot so any
        /// profile (including a failover profile) can resend it; pass null to
        /// acknowledge a successful send.
        /// </summary>
        void SetPendingOutboundPayload(string? payload) { }

        bool CaptureStdOut(string task_id);
        bool ReleaseStdOut();
        bool StdIsBusy();
        Task<string> GetStdOut();
    }

    public static class MessageManagerExtensions
    {
        public static void Write(this IMessageManager messageManager, string? output, string task_id, bool completed) =>
            messageManager.Write(output, task_id, completed, string.Empty);

        public static void WriteLine(this IMessageManager messageManager, string? output, string task_id, bool completed, string status) =>
            messageManager.Write(output + Environment.NewLine, task_id, completed, status);

        public static void WriteLine(this IMessageManager messageManager, string? output, string task_id, bool completed) =>
            messageManager.WriteLine(output, task_id, completed, string.Empty);

        /// <summary>
        /// Serializes <paramref name="payload"/> using a source-generated <see cref="JsonTypeInfo{T}"/>
        /// and emits it as a standalone JSON <c>user_output</c>.
        /// </summary>
        public static void WriteJson<T>(
            this IMessageManager messageManager,
            string task_id,
            T payload,
            JsonTypeInfo<T> typeInfo,
            bool completed = true,
            string status = "") =>
            messageManager.WriteRawJson(task_id, JsonSerializer.Serialize(payload, typeInfo), completed, status);

        public static void WriteJson<T>(
            this IMessageManager messageManager,
            string task_id,
            T payload,
            JsonTypeInfo<T> typeInfo,
            Dictionary<string, string>? processResponse,
            bool completed = true,
            string status = "") =>
            messageManager.WriteRawJson(task_id, JsonSerializer.Serialize(payload, typeInfo), processResponse, completed, status);

        private const int DefaultPreviewLimit = 5;

        public static string FormatItemPreview(IReadOnlyList<string> items, int maxItems = DefaultPreviewLimit, string separator = ", ")
        {
            if (items.Count <= maxItems)
            {
                return string.Join(separator, items);
            }

            return $"{string.Join(separator, items.Take(maxItems))}{separator}...";
        }

        public static Dictionary<string, string> CreateEventMap(string action, string message, string? host = null)
        {
            string line = SerializeProcessEvent(action, message, host);
            return new Dictionary<string, string> { ["ev"] = line };
        }

        public static Dictionary<string, string> CreateEventsMap(params (string Action, string Message, string? Host)[] events)
        {
            var lines = new List<string>(events.Length);
            foreach (var ev in events)
            {
                if (!string.IsNullOrEmpty(ev.Action) && !string.IsNullOrEmpty(ev.Message))
                {
                    lines.Add(SerializeProcessEvent(ev.Action, ev.Message, ev.Host));
                }
            }

            return lines.Count == 0
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["ev"] = string.Join("\n", lines) };
        }

        public static void WriteEvent(
            this IMessageManager messageManager,
            string task_id,
            string action,
            string message,
            string? host = null)
        {
            if (string.IsNullOrEmpty(task_id) || string.IsNullOrEmpty(action) || string.IsNullOrEmpty(message))
            {
                return;
            }

            messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = task_id,
                completed = false,
                process_response = CreateEventMap(action, message, host),
            });
        }

        private static string SerializeProcessEvent(string action, string message, string? host) =>
            NormalizeNdJsonLine(JsonSerializer.Serialize(
                new ProcessEvent
                {
                    Action = action,
                    Message = message,
                    Host = string.IsNullOrWhiteSpace(host) ? null : host.Trim(),
                },
                StructuredOutputJsonContext.Default.ProcessEvent));

        /// <summary>
        /// Serializes <paramref name="record"/> as a single NDJSON line terminated with <c>\n</c>.
        /// </summary>
        public static void WriteNdJson<T>(
            this IMessageManager messageManager,
            string task_id,
            T record,
            JsonTypeInfo<T> typeInfo,
            bool completed = false,
            string status = "") =>
            messageManager.WriteRawNdJson(task_id, JsonSerializer.Serialize(record, typeInfo), completed, status);

        public static void WriteNdJson<T>(
            this IMessageManager messageManager,
            string task_id,
            T record,
            JsonTypeInfo<T> typeInfo,
            Dictionary<string, string>? processResponse,
            bool completed = false,
            string status = "")
        {
            if (string.IsNullOrEmpty(task_id))
            {
                return;
            }

            string line = NormalizeNdJsonLine(JsonSerializer.Serialize(record, typeInfo));
            if (processResponse is not { Count: > 0 })
            {
                messageManager.WriteRawNdJson(task_id, line, completed, status);
                return;
            }

            messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = task_id,
                user_output = line + "\n",
                completed = completed,
                status = status,
                process_response = processResponse,
            });
        }

        /// <summary>
        /// Marks a streaming/NDJSON task completed without appending prose to <c>user_output</c>.
        /// </summary>
        public static void WriteComplete(this IMessageManager messageManager, string task_id, string status = "") =>
            messageManager.Write(string.Empty, task_id, true, status);

        public static void WriteComplete(
            this IMessageManager messageManager,
            string task_id,
            Dictionary<string, string>? processResponse,
            string status = "")
        {
            if (string.IsNullOrEmpty(task_id))
            {
                return;
            }

            if (processResponse is not { Count: > 0 })
            {
                messageManager.Write(string.Empty, task_id, true, status);
                return;
            }

            messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = task_id,
                user_output = string.Empty,
                completed = true,
                status = status,
                process_response = processResponse,
            });
        }

        /// <summary>
        /// Emits a structured <see cref="ErrorOutput"/> as a single NDJSON line with <c>status = "error"</c>.
        /// </summary>
        public static void WriteNdJsonError(
            this IMessageManager messageManager,
            string task_id,
            string error,
            string? code = null,
            bool completed = true) =>
            messageManager.WriteRawNdJson(task_id, SerializeError(error, code), completed, "error");

        public static string NormalizeNdJsonLine(string jsonLine) =>
            jsonLine.TrimEnd('\r', '\n')
                .Replace("\r\n", " ", StringComparison.Ordinal)
                .Replace('\r', ' ')
                .Replace('\n', ' ');

        public static string SerializeError(string error, string? code) =>
            JsonSerializer.Serialize(
                new ErrorOutput { Error = error, Code = code },
                StructuredOutputJsonContext.Default.ErrorOutput);
    }
}
