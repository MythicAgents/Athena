using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Agent
{
    internal sealed class SafeWin32Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeWin32Handle() : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => WindowsNativeMethods.CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        public fixed ushort szExeFile[WindowsNativeMethods.MaxPath];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    internal static partial class WindowsNativeMethods
    {
        internal const int MaxPath = 260;
        internal const int ErrorNoMoreFiles = 18;
        internal const int ErrorInsufficientBuffer = 122;

        internal const uint Th32csSnapProcess = 0x00000002;
        internal const uint ProcessQueryLimitedInformation = 0x1000;
        internal const uint TokenQuery = 0x0008;
        internal const int TokenUserClass = 1;
        internal const uint GwOwner = 4;

        internal const int ProcessCommandLineInformation = 60;
        internal const int StatusSuccess = 0;
        internal const int StatusBufferOverflow = unchecked((int)0x80000005);
        internal const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        internal const int StatusBufferTooSmall = unchecked((int)0xC0000023);

        internal const ushort ImageFileMachineUnknown = 0x0000;
        internal const ushort ImageFileMachineI386 = 0x014C;
        internal const ushort ImageFileMachineArm = 0x01C0;
        internal const ushort ImageFileMachineArmNt = 0x01C4;
        internal const ushort ImageFileMachineIa64 = 0x0200;
        internal const ushort ImageFileMachineAmd64 = 0x8664;
        internal const ushort ImageFileMachineArm64 = 0xAA64;

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial SafeWin32Handle CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [LibraryImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static unsafe partial bool Process32FirstW(SafeWin32Handle hSnapshot, PROCESSENTRY32W* lppe);

        [LibraryImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static unsafe partial bool Process32NextW(SafeWin32Handle hSnapshot, PROCESSENTRY32W* lppe);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool CloseHandle(IntPtr hObject);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial SafeWin32Handle OpenProcess(
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwProcessId);

        [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static unsafe partial bool QueryFullProcessImageNameW(
            SafeWin32Handle hProcess,
            uint dwFlags,
            ushort* lpExeName,
            ref uint lpdwSize);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetProcessTimes(
            SafeWin32Handle hProcess,
            out long lpCreationTime,
            out long lpExitTime,
            out long lpKernelTime,
            out long lpUserTime);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsWow64Process2(
            SafeWin32Handle hProcess,
            out ushort pProcessMachine,
            out ushort pNativeMachine);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsWow64Process(
            SafeWin32Handle hProcess,
            [MarshalAs(UnmanagedType.Bool)] out bool wow64Process);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial IntPtr LocalFree(IntPtr hMem);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool OpenProcessToken(
            SafeWin32Handle processHandle,
            uint desiredAccess,
            out SafeWin32Handle tokenHandle);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static unsafe partial bool GetTokenInformation(
            SafeWin32Handle tokenHandle,
            int tokenInformationClass,
            byte* tokenInformation,
            uint tokenInformationLength,
            out uint returnLength);

        [LibraryImport("advapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsValidSid(IntPtr pSid);

        [LibraryImport("advapi32.dll")]
        internal static partial uint GetLengthSid(IntPtr pSid);

        [LibraryImport("advapi32.dll", EntryPoint = "LookupAccountSidW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static unsafe partial bool LookupAccountSidW(
            string? lpSystemName,
            IntPtr lpSid,
            ushort* lpName,
            ref uint cchName,
            ushort* lpReferencedDomainName,
            ref uint cchReferencedDomainName,
            out int peUse);

        [LibraryImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        [LibraryImport("ntdll.dll")]
        internal static unsafe partial int NtQueryInformationProcess(
            SafeWin32Handle processHandle,
            int processInformationClass,
            void* processInformation,
            uint processInformationLength,
            out uint returnLength);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static unsafe partial bool EnumWindows(
            delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> lpEnumFunc,
            IntPtr lParam);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool IsWindowVisible(IntPtr hWnd);

        [LibraryImport("user32.dll")]
        internal static partial IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [LibraryImport("user32.dll")]
        internal static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW", SetLastError = true)]
        internal static partial int GetWindowTextLengthW(IntPtr hWnd);

        [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        internal static unsafe partial int GetWindowTextW(IntPtr hWnd, ushort* lpString, int nMaxCount);
    }
}
