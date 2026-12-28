using Agent.Interfaces;
using Agent.Models;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace get_localgroup
{
    internal sealed record LocalGroupRecord(string Name, string Comment);
}

namespace Agent
{
    internal sealed class LocalGroupEntryOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("comment")]
        public string Comment { get; set; } = string.Empty;
    }

    internal sealed class GetLocalGroupOutput
    {
        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("group")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Group { get; set; }

        [JsonPropertyName("groups")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<LocalGroupEntryOutput>? Groups { get; set; }

        [JsonPropertyName("members")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Members { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(GetLocalGroupOutput))]
    internal partial class GetLocalGroupJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int NerrSuccess = 0;
        private const int MaxPreferredLength = -1;

        public string Name => "get-localgroup";

        [DllImport("NetAPI32.dll", CharSet = CharSet.Unicode)]
        public static extern int NetLocalGroupGetMembers(
            [MarshalAs(UnmanagedType.LPWStr)] string? servername,
            [MarshalAs(UnmanagedType.LPWStr)] string localgroupname,
            int level,
            out IntPtr bufptr,
            int prefmaxlen,
            out int entriesread,
            out int totalentries,
            IntPtr resume_handle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct LOCALGROUP_MEMBERS_INFO_2
        {
            public IntPtr lgrmi2_sid;
            public int lgrmi2_sidusage;
            public string lgrmi2_domainandname;
        }

        [DllImport("Netapi32.dll")]
        internal static extern int NetLocalGroupEnum(
            [MarshalAs(UnmanagedType.LPWStr)] string? servername,
            int level,
            out IntPtr bufptr,
            int prefmaxlen,
            out int entriesread,
            out int totalentries,
            ref int resume_handle);

        [StructLayout(LayoutKind.Sequential)]
        internal struct LOCALGROUP_USERS_INFO_1
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string name;
            [MarshalAs(UnmanagedType.LPWStr)] public string comment;
        }

        [DllImport("Netapi32.dll")]
        internal static extern int NetApiBufferFree(IntPtr buffer);

        private readonly Func<string?, IReadOnlyList<get_localgroup.LocalGroupRecord>> _getAllLocalGroups;
        private readonly Func<string?, string, IReadOnlyList<string>> _getLocalGroupMembers;
        private IMessageManager messageManager { get; }
        private ITokenManager? tokenManager { get; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, GetAllLocalGroupsNative, GetLocalGroupMembersNative)
        {
            this.tokenManager = tokenManager;
        }

        internal Plugin(
            IMessageManager messageManager,
            Func<string?, IReadOnlyList<get_localgroup.LocalGroupRecord>> getAllLocalGroups,
            Func<string?, string, IReadOnlyList<string>> getLocalGroupMembers)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(getAllLocalGroups);
            ArgumentNullException.ThrowIfNull(getLocalGroupMembers);
            this.messageManager = messageManager;
            this._getAllLocalGroups = getAllLocalGroups;
            this._getLocalGroupMembers = getLocalGroupMembers;
        }

        public Task Execute(ServerJob job)
        {
            GetLocalGroupArgs? args;
            try
            {
                args = WireJson.Deserialize<GetLocalGroupArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse parameters: {ex.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_arguments");
                return Task.CompletedTask;
            }

            string? targetHost = string.IsNullOrEmpty(args.hostname) ? null : args.hostname;
            try
            {
                GetLocalGroupOutput output;
                if (!string.IsNullOrEmpty(args.group))
                {
                    IReadOnlyList<string> members = _getLocalGroupMembers(targetHost, args.group);
                    output = new GetLocalGroupOutput
                    {
                        Host = targetHost ?? string.Empty,
                        Group = args.group,
                        Members = members.ToList(),
                    };
                }
                else
                {
                    IReadOnlyList<get_localgroup.LocalGroupRecord> groups = _getAllLocalGroups(targetHost);
                    output = new GetLocalGroupOutput
                    {
                        Host = targetHost ?? string.Empty,
                        Groups = groups.Select(g => new LocalGroupEntryOutput
                        {
                            Name = g.Name ?? string.Empty,
                            Comment = g.Comment ?? string.Empty,
                        }).ToList(),
                    };
                }

                string apiMessage = !string.IsNullOrEmpty(args.group)
                    ? $"NetLocalGroupGetMembers {args.group}"
                    : "NetLocalGroupEnum";
                messageManager.WriteJson(
                    job.task.id,
                    output,
                    GetLocalGroupJsonContext.Default.GetLocalGroupOutput,
                    MessageManagerExtensions.CreateEventMap("ac", apiMessage, targetHost));
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, ex.Message, "get_localgroup_error");
            }

            return Task.CompletedTask;
        }

        private static IReadOnlyList<string> GetLocalGroupMembersNative(string? serverName, string groupName)
        {
            var members = new List<string>();
            IntPtr bufPtr = IntPtr.Zero;
            try
            {
                int val = NetLocalGroupGetMembers(serverName, groupName, 2, out bufPtr, MaxPreferredLength, out int entriesRead, out _, IntPtr.Zero);
                if (val != NerrSuccess)
                {
                    throw new InvalidOperationException($"NetLocalGroupGetMembers failed: {val}");
                }

                int structSize = Marshal.SizeOf<LOCALGROUP_MEMBERS_INFO_2>();
                IntPtr iter = bufPtr;
                for (int i = 0; i < entriesRead; i++)
                {
                    var member = Marshal.PtrToStructure<LOCALGROUP_MEMBERS_INFO_2>(iter);
                    iter = (IntPtr)((long)iter + structSize);
                    members.Add(member.lgrmi2_domainandname ?? string.Empty);
                }
            }
            finally
            {
                if (bufPtr != IntPtr.Zero)
                {
                    NetApiBufferFree(bufPtr);
                }
            }

            return members;
        }

        private static IReadOnlyList<get_localgroup.LocalGroupRecord> GetAllLocalGroupsNative(string? serverName)
        {
            IntPtr buffer = IntPtr.Zero;
            int handle = 0;
            var groups = new List<get_localgroup.LocalGroupRecord>();

            try
            {
                int res = NetLocalGroupEnum(serverName, 1, out buffer, MaxPreferredLength, out int read, out _, ref handle);
                if (res != NerrSuccess)
                {
                    throw new InvalidOperationException($"NetLocalGroupEnum failed: {res}");
                }

                int structSize = Marshal.SizeOf<LOCALGROUP_USERS_INFO_1>();
                IntPtr ptr = buffer;
                for (int i = 0; i < read; i++)
                {
                    var group = Marshal.PtrToStructure<LOCALGROUP_USERS_INFO_1>(ptr);
                    groups.Add(new get_localgroup.LocalGroupRecord(group.name ?? string.Empty, group.comment ?? string.Empty));
                    ptr = (IntPtr)((long)ptr + structSize);
                }
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    NetApiBufferFree(buffer);
                }
            }

            return groups;
        }
    }
}
