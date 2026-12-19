using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Runtime.InteropServices;
using System.Text;

namespace get_shares
{
    internal sealed record ShareRecord(string NetName, uint ShareType, string Remark);
}

namespace Agent
{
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
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (!TryParseTargets(args, out string[] targets, out string? errorMessage))
                {
                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        completed = true,
                        user_output = errorMessage ?? "No hosts found.",
                        task_id = job.task.id,
                        status = "error",
                    });
                    return Task.CompletedTask;
                }

                foreach (string server in targets)
                {
                    var sb = new StringBuilder();
                    try
                    {
                        IReadOnlyList<get_shares.ShareRecord> shares = _shareEnumerator(server);
                        sb.AppendLine($"List of Shares on {server}:\r\n");
                        sb.AppendLine("Share Name\tComment\t\tType");
                        sb.AppendLine("--------------------------------------------");
                        foreach (var s in shares)
                        {
                            sb.AppendLine($"{s.NetName}\t\t{s.Remark}\t{s.ShareType}");
                        }
                    }
                    catch (Exception e)
                    {
                        sb.AppendLine(server);
                        sb.AppendLine(e.ToString());
                    }

                    sb.AppendLine();
                    messageManager.Write(sb.ToString(), job.task.id, false);
                }
            }
            catch (Exception e)
            {
                messageManager.Write(e.ToString(), job.task.id, true, "error");
                return Task.CompletedTask;
            }

            messageManager.Write("Finished executing.", job.task.id, true);
            return Task.CompletedTask;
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
                    shareInfos.Add(new get_shares.ShareRecord($"ERROR CODE = {ret}", 0, string.Empty));
                    return shareInfos;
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
