using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace get_sessions
{
    internal sealed record SessionRecord(string ClientName, string UserName, uint ActiveSeconds, uint IdleSeconds);
}

namespace Agent
{
    internal sealed class SessionEntryOutput
    {
        [JsonPropertyName("session_id")]
        public int SessionId { get; set; }

        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        [JsonPropertyName("client_name")]
        public string ClientName { get; set; } = string.Empty;

        [JsonPropertyName("active_seconds")]
        public uint ActiveSeconds { get; set; }

        [JsonPropertyName("idle_seconds")]
        public uint IdleSeconds { get; set; }
    }

    internal sealed class HostSessionsOutput
    {
        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("sessions")]
        public List<SessionEntryOutput> Sessions { get; set; } = new();

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(HostSessionsOutput))]
    internal partial class GetSessionsJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int DefaultDelayMs = 10000;
        private const int NerrSuccess = 0;
        private const int ErrorMoreData = 234;

        public string Name => "get-sessions";

        [DllImport("netapi32.dll", SetLastError = true)]
        private static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("netapi32.dll", SetLastError = true)]
        private static extern int NetSessionEnum(
            [In, MarshalAs(UnmanagedType.LPWStr)] string ServerName,
            [In, MarshalAs(UnmanagedType.LPWStr)] string? UncClientName,
            [In, MarshalAs(UnmanagedType.LPWStr)] string? UserName,
            int Level,
            out IntPtr bufptr,
            int prefmaxlen,
            ref int entriesread,
            ref int totalentries,
            ref int resume_handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct SESSION_INFO_10
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string sesi10_cname;
            [MarshalAs(UnmanagedType.LPWStr)] public string sesi10_username;
            public uint sesi10_time;
            public uint sesi10_idle_time;
        }

        private readonly Func<string, IReadOnlyList<get_sessions.SessionRecord>> _sessionEnumerator;
        private readonly int _interTargetDelayMs;
        private IMessageManager messageManager { get; }
        private ITokenManager? tokenManager { get; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, EnumerateSessionsNative, DefaultDelayMs)
        {
            this.tokenManager = tokenManager;
        }

        internal Plugin(
            IMessageManager messageManager,
            Func<string, IReadOnlyList<get_sessions.SessionRecord>> sessionEnumerator,
            int interTargetDelayMs = 0)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(sessionEnumerator);
            this.messageManager = messageManager;
            this._sessionEnumerator = sessionEnumerator;
            this._interTargetDelayMs = interTargetDelayMs;
        }

        public Task Execute(ServerJob job)
        {
            string[] targets;
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (!TryParseTargets(args, out targets, out string? errorMessage))
                {
                    messageManager.WriteError(job.task.id, errorMessage ?? "No targets provided.", "invalid_arguments");
                    return Task.CompletedTask;
                }
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.Message, "get_sessions_error");
                return Task.CompletedTask;
            }

            var succeededHosts = new List<string>();
            try
            {
                for (int idx = 0; idx < targets.Length; idx++)
                {
                    string server = targets[idx];
                    HostSessionsOutput record = QueryHostSessions(server);
                    if (record.Error is null)
                    {
                        succeededHosts.Add(server);
                    }

                    messageManager.WriteNdJson(job.task.id, record, GetSessionsJsonContext.Default.HostSessionsOutput);

                    if (_interTargetDelayMs > 0 && idx < targets.Length - 1)
                    {
                        Thread.Sleep(_interTargetDelayMs);
                    }
                }
            }
            catch (Exception e)
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new ErrorOutput { Error = e.ToString(), Code = "get_sessions_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: true,
                    status: "error");
                return Task.CompletedTask;
            }

            messageManager.WriteComplete(job.task.id, BuildSessionSummaryEvent(succeededHosts));
            return Task.CompletedTask;
        }

        private static Dictionary<string, string>? BuildSessionSummaryEvent(List<string> hosts)
        {
            if (hosts.Count == 0)
            {
                return null;
            }

            if (hosts.Count == 1)
            {
                return MessageManagerExtensions.CreateEventMap("ac", $"NetSessionEnum {hosts[0]}", hosts[0]);
            }

            string preview = MessageManagerExtensions.FormatItemPreview(hosts);
            return MessageManagerExtensions.CreateEventMap("ac", $"NetSessionEnum {hosts.Count} hosts ({preview})");
        }

        private HostSessionsOutput QueryHostSessions(string server)
        {
            try
            {
                IReadOnlyList<get_sessions.SessionRecord> results = _sessionEnumerator(server);
                var entries = new List<SessionEntryOutput>(results.Count);
                for (int sess = 0; sess < results.Count; sess++)
                {
                    get_sessions.SessionRecord result = results[sess];
                    entries.Add(new SessionEntryOutput
                    {
                        SessionId = sess,
                        Username = result.UserName ?? string.Empty,
                        ClientName = result.ClientName ?? string.Empty,
                        ActiveSeconds = result.ActiveSeconds,
                        IdleSeconds = result.IdleSeconds,
                    });
                }

                return new HostSessionsOutput
                {
                    Host = server,
                    Sessions = entries,
                    Error = null,
                };
            }
            catch (Exception e)
            {
                return new HostSessionsOutput
                {
                    Host = server,
                    Sessions = new List<SessionEntryOutput>(),
                    Error = e.Message,
                };
            }
        }

        private static bool TryParseTargets(Dictionary<string, string> args, out string[] targets, out string? errorMessage)
        {
            targets = Array.Empty<string>();
            errorMessage = null;

            if (args.TryGetValue("targetlist", out string? targetList))
            {
                if (string.IsNullOrWhiteSpace(targetList))
                {
                    errorMessage = "A file was provided but contained no data";
                    return false;
                }

                targets = GetTargetsFromFile(Convert.FromBase64String(targetList)).ToArray();
            }
            else if (args.TryGetValue("hosts", out string? hosts) && !string.IsNullOrWhiteSpace(hosts))
            {
                targets = hosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            if (targets.Length == 0)
            {
                errorMessage = "No targets provided.";
                return false;
            }

            return true;
        }

        private static IReadOnlyList<get_sessions.SessionRecord> EnumerateSessionsNative(string server)
        {
            var sessions = new List<get_sessions.SessionRecord>();
            int structSize = Marshal.SizeOf<SESSION_INFO_10>();
            int resume = 0;
            int res;

            do
            {
                IntPtr bufPtr = IntPtr.Zero;
                int entriesRead = 0;
                int totalEntries = 0;
                try
                {
                    res = NetSessionEnum(server, null, null, 10, out bufPtr, -1, ref entriesRead, ref totalEntries, ref resume);
                    if (res != ErrorMoreData && res != NerrSuccess)
                    {
                        throw new InvalidOperationException($"NetSessionEnum failed with error code {res}");
                    }

                    if (bufPtr != IntPtr.Zero)
                    {
                        long p = bufPtr.ToInt64();
                        for (int i = 0; i < entriesRead; i++)
                        {
                            SESSION_INFO_10 si = Marshal.PtrToStructure<SESSION_INFO_10>(new IntPtr(p));
                            sessions.Add(new get_sessions.SessionRecord(si.sesi10_cname, si.sesi10_username, si.sesi10_time, si.sesi10_idle_time));
                            p += structSize;
                        }
                    }
                }
                finally
                {
                    if (bufPtr != IntPtr.Zero)
                    {
                        NetApiBufferFree(bufPtr);
                    }
                }
            }
            while (res == ErrorMoreData);

            return sessions;
        }

        private static IEnumerable<string> GetTargetsFromFile(byte[] b)
        {
            string allData = Misc.GetEncoding(b).GetString(b);
            return allData.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }
}
