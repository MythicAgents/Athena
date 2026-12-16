using Agent.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Agent
{
    public class ProcessHelper
    {
        private const int ERROR_NO_MORE_FILES = 18;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, [Out] char[] lpExeName, ref int lpdwSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        public static bool TryGetProcessesWithParent(out List<ServerProcessInfo> returnProcs, out string error)
        {
            returnProcs = new List<ServerProcessInfo>();
            error = string.Empty;

            IntPtr snapshotHandle = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshotHandle == IntPtr.Zero || snapshotHandle == INVALID_HANDLE_VALUE)
            {
                error = $"Failed to create snapshot of processes (Win32 error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            Process[]? procs = null;
            try
            {
                PROCESSENTRY32 processEntry = new PROCESSENTRY32();
                processEntry.dwSize = (uint)Marshal.SizeOf(processEntry);

                if (!Process32First(snapshotHandle, ref processEntry))
                {
                    error = $"Failed to retrieve the first process entry (Win32 error {Marshal.GetLastWin32Error()}).";
                    return false;
                }

                procs = Process.GetProcesses();
                var procMap = new Dictionary<int, Process>(procs.Length);
                foreach (var p in procs)
                {
                    procMap[p.Id] = p;
                }

                do
                {
                    int pid = (int)processEntry.th32ProcessID;
                    int ppid = (int)processEntry.th32ParentProcessID;

                    if (procMap.TryGetValue(pid, out var proc))
                    {
                        string? binPath = null;
                        string description = string.Empty;
                        try
                        {
                            description = proc.MainWindowTitle;
                            binPath = proc.MainModule?.FileName;
                        }
                        catch
                        {
                            // Access denied for elevated/protected processes
                        }

                        returnProcs.Add(new ServerProcessInfo()
                        {
                            parent_process_id = ppid,
                            process_id = pid,
                            name = processEntry.szExeFile,
                            bin_path = binPath,
                            description = description,
                        });
                    }
                    else
                    {
                        returnProcs.Add(new ServerProcessInfo()
                        {
                            parent_process_id = ppid,
                            process_id = pid,
                            name = processEntry.szExeFile,
                            description = string.Empty,
                        });
                    }
                }
                while (Process32Next(snapshotHandle, ref processEntry));

                return true;
            }
            finally
            {
                CloseHandle(snapshotHandle);
                if (procs is not null)
                {
                    foreach (var p in procs)
                    {
                        p.Dispose();
                    }
                }
            }
        }

        public static List<ServerProcessInfo> GetProcessesWithParent()
        {
            TryGetProcessesWithParent(out var procs, out _);
            return procs;
        }
    }
}
