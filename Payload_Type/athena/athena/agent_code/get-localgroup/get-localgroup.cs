using Agent.Interfaces;
using Agent.Models;
using System.Runtime.InteropServices;

namespace Agent
{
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

        private readonly Func<string?, List<string>> _getAllLocalGroups;
        private readonly Func<string?, string, List<string>> _getLocalGroupMembers;
        private IMessageManager messageManager { get; }
        private ITokenManager? tokenManager { get; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, GetAllLocalGroupsNative, GetLocalGroupMembersNative)
        {
            this.tokenManager = tokenManager;
        }

        internal Plugin(
            IMessageManager messageManager,
            Func<string?, List<string>> getAllLocalGroups,
            Func<string?, string, List<string>> getLocalGroupMembers)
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
                messageManager.WriteLine($"Failed to parse parameters: {ex.Message}", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                messageManager.WriteLine("Invalid parameters.", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            string? targetHost = string.IsNullOrEmpty(args.hostname) ? null : args.hostname;
            List<string> lines = !string.IsNullOrEmpty(args.group)
                ? _getLocalGroupMembers(targetHost, args.group)
                : _getAllLocalGroups(targetHost);

            messageManager.AddTaskResponse(new TaskResponse
            {
                task_id = job.task.id,
                user_output = string.Join(Environment.NewLine, lines),
                completed = true,
            });
            return Task.CompletedTask;
        }

        private static List<string> GetLocalGroupMembersNative(string? serverName, string groupName)
        {
            var members = new List<string>();
            IntPtr bufPtr = IntPtr.Zero;
            try
            {
                int val = NetLocalGroupGetMembers(serverName, groupName, 2, out bufPtr, MaxPreferredLength, out int entriesRead, out _, IntPtr.Zero);
                if (val != NerrSuccess)
                {
                    return new List<string> { $"NetLocalGroupGetMembers failed: {val}" };
                }

                int structSize = Marshal.SizeOf<LOCALGROUP_MEMBERS_INFO_2>();
                IntPtr iter = bufPtr;
                for (int i = 0; i < entriesRead; i++)
                {
                    var member = Marshal.PtrToStructure<LOCALGROUP_MEMBERS_INFO_2>(iter);
                    iter = (IntPtr)((long)iter + structSize);
                    members.Add(member.lgrmi2_domainandname);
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

        private static List<string> GetAllLocalGroupsNative(string? serverName)
        {
            IntPtr buffer = IntPtr.Zero;
            int handle = 0;
            var groups = new List<string>();

            try
            {
                int res = NetLocalGroupEnum(serverName, 1, out buffer, MaxPreferredLength, out int read, out _, ref handle);
                if (res != NerrSuccess)
                {
                    return new List<string> { $"NetLocalGroupEnum failed: {res}" };
                }

                int structSize = Marshal.SizeOf<LOCALGROUP_USERS_INFO_1>();
                IntPtr ptr = buffer;
                for (int i = 0; i < read; i++)
                {
                    var group = Marshal.PtrToStructure<LOCALGROUP_USERS_INFO_1>(ptr);
                    groups.Add($"{group.name}\t\t\t{group.comment}");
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
