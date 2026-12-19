using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace get_shares
{
    internal sealed record ShareRecord(string NetName, uint ShareType, string Remark);
}

namespace Agent
{
    internal sealed class ShareEntryOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public uint Type { get; set; }

        [JsonPropertyName("remark")]
        public string Remark { get; set; } = string.Empty;
    }

    internal sealed class HostSharesOutput
    {
        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("shares")]
        public List<ShareEntryOutput> Shares { get; set; } = new();

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(HostSharesOutput))]
    internal partial class GetSharesJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "get-shares";

        [DllImport("Netapi32.dll", SetLastError = true)]
        private static extern int NetApiBufferFree(IntPtr Buffer);

        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetShareEnum(
            StringBuilder ServerName,
            int level,
            ref IntPtr bufPtr,
            uint prefmaxlen,
            ref int entriesread,
            ref int totalentries,
            ref int resume_handle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHARE_INFO_1
        {
            public string shi1_netname;
            public uint shi1_type;
            public string shi1_remark;

            public SHARE_INFO_1(string sharename, uint sharetype, string remark)
            {
                this.shi1_netname = sharename;
                this.shi1_type = sharetype;
                this.shi1_remark = remark;
            }

            public override string ToString() => shi1_netname;
        }

        private const uint MaxPreferredLength = 0xFFFFFFFF;
        private const int NerrSuccess = 0;

        private readonly Func<string, IReadOnlyList<get_shares.ShareRecord>> _shareEnumerator;
        private IMessageManager messageManager { get; }
        private ITokenManager? tokenManager { get; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, EnumerateSharesNative)
        {
            this.tokenManager = tokenManager;
        }

        internal Plugin(IMessageManager messageManager, Func<string, IReadOnlyList<get_shares.ShareRecord>> shareEnumerator)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(shareEnumerator);
            this.messageManager = messageManager;
            this._shareEnumerator = shareEnumerator;
        }

        public Task Execute(ServerJob job)
        {
            string[] targets;
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (!TryParseTargets(args, out targets, out string? errorMessage))
                {
                    messageManager.WriteError(job.task.id, errorMessage ?? "No hosts found.", "invalid_arguments");
                    return Task.CompletedTask;
                }
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.Message, "get_shares_error");
                return Task.CompletedTask;
            }

            try
            {
                foreach (string server in targets)
                {
                    HostSharesOutput record = QueryHostShares(server);
                    messageManager.WriteNdJson(job.task.id, record, GetSharesJsonContext.Default.HostSharesOutput);
                }
            }
            catch (Exception e)
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new ErrorOutput { Error = e.ToString(), Code = "get_shares_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: true,
                    status: "error");
                return Task.CompletedTask;
            }

            messageManager.WriteComplete(job.task.id);
            return Task.CompletedTask;
        }

        private HostSharesOutput QueryHostShares(string server)
        {
            try
            {
                IReadOnlyList<get_shares.ShareRecord> shares = _shareEnumerator(server);
                var entries = new List<ShareEntryOutput>(shares.Count);
                foreach (get_shares.ShareRecord share in shares)
                {
                    entries.Add(new ShareEntryOutput
                    {
                        Name = share.NetName ?? string.Empty,
                        Type = share.ShareType,
                        Remark = share.Remark ?? string.Empty,
                    });
                }

                return new HostSharesOutput
                {
                    Host = server,
                    Shares = entries,
                    Error = null,
                };
            }
            catch (Exception e)
            {
                return new HostSharesOutput
                {
                    Host = server,
                    Shares = new List<ShareEntryOutput>(),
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
                    errorMessage = "No hosts specified.";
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
                errorMessage = "No hosts found.";
                return false;
            }

            return true;
        }

        private static IReadOnlyList<get_shares.ShareRecord> EnumerateSharesNative(string serverName)
        {
            var shareInfos = new List<get_shares.ShareRecord>();
            int entriesread = 0;
            int totalentries = 0;
            int resumeHandle = 0;
            int structSize = Marshal.SizeOf<SHARE_INFO_1>();
            IntPtr bufPtr = IntPtr.Zero;
            var server = new StringBuilder(serverName);

            try
            {
                int ret = NetShareEnum(server, 1, ref bufPtr, MaxPreferredLength, ref entriesread, ref totalentries, ref resumeHandle);
                if (ret != NerrSuccess)
                {
                    throw new InvalidOperationException($"NetShareEnum failed with error code {ret}");
                }

                IntPtr currentPtr = bufPtr;
                for (int i = 0; i < entriesread; i++)
                {
                    SHARE_INFO_1 shi1 = Marshal.PtrToStructure<SHARE_INFO_1>(currentPtr);
                    shareInfos.Add(new get_shares.ShareRecord(shi1.shi1_netname, shi1.shi1_type, shi1.shi1_remark));
                    currentPtr = new IntPtr(currentPtr.ToInt64() + structSize);
                }

                return shareInfos;
            }
            finally
            {
                if (bufPtr != IntPtr.Zero)
                {
                    NetApiBufferFree(bufPtr);
                }
            }
        }

        private static IEnumerable<string> GetTargetsFromFile(byte[] b)
        {
            string allData = Misc.GetEncoding(b).GetString(b);
            return allData.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }
}
