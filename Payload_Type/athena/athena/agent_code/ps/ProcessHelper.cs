using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Agent.Models;

namespace Agent
{
    public static class ProcessHelper
    {
        private const int InitialPathBufferChars = 1024;
        private const int MaxPathBufferChars = 32768;
        private const int InitialTokenBufferBytes = 256;
        private const int InitialAccountBufferChars = 256;
        private const int InitialCommandLineBufferBytes = 512;
        private const int MaxCommandLineBufferBytes = 1024 * 1024;
        private const int MaxWindowTitleChars = 4096;

        private static readonly bool s_hasIsWow64Process2 = HasKernel32Export("IsWow64Process2");

        [SupportedOSPlatform("windows")]
        public static unsafe bool TryGetProcessesWithParent(out List<ServerProcessInfo> returnProcs, out string error)
        {
            returnProcs = new List<ServerProcessInfo>();
            error = string.Empty;

            using SafeWin32Handle snapshotHandle = WindowsNativeMethods.CreateToolhelp32Snapshot(
                WindowsNativeMethods.Th32csSnapProcess,
                0);
            if (snapshotHandle.IsInvalid)
            {
                error = $"Failed to create snapshot of processes (Win32 error {Marshal.GetLastPInvokeError()}).";
                return false;
            }

            PROCESSENTRY32W processEntry = default;
            processEntry.dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>();

            if (!WindowsNativeMethods.Process32FirstW(snapshotHandle, &processEntry))
            {
                error = $"Failed to retrieve the first process entry (Win32 error {Marshal.GetLastPInvokeError()}).";
                return false;
            }

            Dictionary<int, string> windowTitles = CollectWindowTitles();
            Dictionary<string, string?> sidCache = new(StringComparer.Ordinal);

            do
            {
                returnProcs.Add(BuildProcessInfo(in processEntry, windowTitles, sidCache));
            }
            while (WindowsNativeMethods.Process32NextW(snapshotHandle, &processEntry));

            int lastError = Marshal.GetLastPInvokeError();
            if (lastError != WindowsNativeMethods.ErrorNoMoreFiles)
            {
                error = $"Failed while enumerating processes (Win32 error {lastError}).";
                return false;
            }

            return true;
        }

        private static unsafe ServerProcessInfo BuildProcessInfo(
            in PROCESSENTRY32W entry,
            Dictionary<int, string> windowTitles,
            Dictionary<string, string?> sidCache)
        {
            int pid = (int)entry.th32ProcessID;
            int ppid = (int)entry.th32ParentProcessID;
            string exeName = ReadFixedUtf16String(in entry);
            windowTitles.TryGetValue(pid, out string? title);

            var info = new ServerProcessInfo
            {
                process_id = pid,
                parent_process_id = ppid,
                name = exeName,
                description = title ?? string.Empty,
            };

            using SafeWin32Handle processHandle = WindowsNativeMethods.OpenProcess(
                WindowsNativeMethods.ProcessQueryLimitedInformation,
                false,
                entry.th32ProcessID);
            if (processHandle.IsInvalid)
            {
                return info;
            }

            info.bin_path = TryGetProcessImagePath(processHandle);
            info.start_time = TryGetProcessStartTime(processHandle);
            info.architecture = TryGetProcessArchitecture(processHandle);
            info.user = TryGetProcessUser(processHandle, sidCache);
            info.command_line = TryGetProcessCommandLine(processHandle);
            return info;
        }

        private static unsafe string ReadFixedUtf16String(in PROCESSENTRY32W entry)
        {
            fixed (ushort* ptr = entry.szExeFile)
            {
                ReadOnlySpan<char> span = new((char*)ptr, WindowsNativeMethods.MaxPath);
                int nullIndex = span.IndexOf('\0');
                return new string(nullIndex >= 0 ? span[..nullIndex] : span);
            }
        }

        private static unsafe Dictionary<int, string> CollectWindowTitles()
        {
            var titles = new Dictionary<int, string>();
            GCHandle handle = GCHandle.Alloc(titles);
            try
            {
                WindowsNativeMethods.EnumWindows(&EnumWindowCallback, GCHandle.ToIntPtr(handle));
            }
            finally
            {
                handle.Free();
            }

            return titles;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static unsafe int EnumWindowCallback(IntPtr hWnd, IntPtr lParam)
        {
            try
            {
                if (!WindowsNativeMethods.IsWindowVisible(hWnd))
                {
                    return 1;
                }

                if (WindowsNativeMethods.GetWindow(hWnd, WindowsNativeMethods.GwOwner) != IntPtr.Zero)
                {
                    return 1;
                }

                _ = WindowsNativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0)
                {
                    return 1;
                }

                var titles = (Dictionary<int, string>?)GCHandle.FromIntPtr(lParam).Target;
                if (titles is null || titles.ContainsKey((int)pid))
                {
                    return 1;
                }

                int length = WindowsNativeMethods.GetWindowTextLengthW(hWnd);
                if (length <= 0)
                {
                    return 1;
                }

                int clampedLength = Math.Min(length, MaxWindowTitleChars);
                ushort* buffer = stackalloc ushort[clampedLength + 1];
                int copied = WindowsNativeMethods.GetWindowTextW(hWnd, buffer, clampedLength + 1);
                if (copied > 0)
                {
                    titles[(int)pid] = new string((char*)buffer, 0, copied);
                }
            }
            catch
            {
                // Never allow managed exceptions to cross native callback boundaries.
            }

            return 1;
        }

        private static unsafe string? TryGetProcessImagePath(SafeWin32Handle processHandle)
        {
            int capacity = InitialPathBufferChars;
            while (capacity <= MaxPathBufferChars)
            {
                char[] buffer = new char[capacity];
                uint size = (uint)buffer.Length;
                fixed (char* ptr = buffer)
                {
                    if (WindowsNativeMethods.QueryFullProcessImageNameW(processHandle, 0, (ushort*)ptr, ref size))
                    {
                        return size > 0 ? new string(buffer, 0, (int)size) : null;
                    }
                }

                if (Marshal.GetLastPInvokeError() != WindowsNativeMethods.ErrorInsufficientBuffer)
                {
                    return null;
                }

                capacity *= 2;
            }

            return null;
        }

        private static long TryGetProcessStartTime(SafeWin32Handle processHandle)
        {
            if (!WindowsNativeMethods.GetProcessTimes(processHandle, out long creationTime, out _, out _, out _))
            {
                return 0;
            }

            if (creationTime <= 0)
            {
                return 0;
            }

            return new DateTimeOffset(DateTime.FromFileTimeUtc(creationTime)).ToUnixTimeMilliseconds();
        }

        private static string? TryGetProcessArchitecture(SafeWin32Handle processHandle)
        {
            if (s_hasIsWow64Process2)
            {
                if (!WindowsNativeMethods.IsWow64Process2(processHandle, out ushort processMachine, out ushort nativeMachine))
                {
                    return null;
                }

                ushort effective = processMachine != WindowsNativeMethods.ImageFileMachineUnknown
                    ? processMachine
                    : nativeMachine;
                return MapMachineArchitecture(effective);
            }

            if (!WindowsNativeMethods.IsWow64Process(processHandle, out bool isWow64))
            {
                return null;
            }

            return isWow64 ? "x86" : MapOsArchitecture(RuntimeInformation.OSArchitecture);
        }

        private static unsafe string? TryGetProcessUser(SafeWin32Handle processHandle, Dictionary<string, string?> sidCache)
        {
            bool opened = WindowsNativeMethods.OpenProcessToken(
                processHandle,
                WindowsNativeMethods.TokenQuery,
                out SafeWin32Handle tokenHandle);
            using (tokenHandle)
            {
                if (!opened || tokenHandle.IsInvalid)
                {
                    return null;
                }

                Span<byte> stackBuffer = stackalloc byte[InitialTokenBufferBytes];
                fixed (byte* ptr = stackBuffer)
                {
                    if (WindowsNativeMethods.GetTokenInformation(
                        tokenHandle,
                        WindowsNativeMethods.TokenUserClass,
                        ptr,
                        (uint)stackBuffer.Length,
                        out uint requiredLength))
                    {
                        return ResolveSidFromTokenBuffer(ptr, sidCache);
                    }

                    if (Marshal.GetLastPInvokeError() != WindowsNativeMethods.ErrorInsufficientBuffer || requiredLength == 0)
                    {
                        return null;
                    }

                    return QueryTokenUserHeap(tokenHandle, requiredLength, sidCache);
                }
            }
        }

        private static unsafe string? QueryTokenUserHeap(
            SafeWin32Handle tokenHandle,
            uint requiredLength,
            Dictionary<string, string?> sidCache)
        {
            byte[] heapBuffer = new byte[requiredLength];
            fixed (byte* heapPtr = heapBuffer)
            {
                if (!WindowsNativeMethods.GetTokenInformation(
                    tokenHandle,
                    WindowsNativeMethods.TokenUserClass,
                    heapPtr,
                    requiredLength,
                    out _))
                {
                    return null;
                }

                return ResolveSidFromTokenBuffer(heapPtr, sidCache);
            }
        }

        private static unsafe string? ResolveSidFromTokenBuffer(byte* tokenBuffer, Dictionary<string, string?> sidCache)
        {
            IntPtr sid = *(IntPtr*)tokenBuffer;
            if (sid == IntPtr.Zero || !WindowsNativeMethods.IsValidSid(sid))
            {
                return null;
            }

            uint sidLength = WindowsNativeMethods.GetLengthSid(sid);
            if (sidLength == 0 || sidLength > InitialTokenBufferBytes)
            {
                return null;
            }

            string cacheKey = Convert.ToBase64String(new ReadOnlySpan<byte>((void*)sid, (int)sidLength));
            if (sidCache.TryGetValue(cacheKey, out string? cached))
            {
                return cached;
            }

            string? resolved = LookupAccountName(sid) ?? ConvertSidToString(sid);
            sidCache[cacheKey] = resolved;
            return resolved;
        }

        private static unsafe string? LookupAccountName(IntPtr sid)
        {
            uint nameCapacity = InitialAccountBufferChars;
            uint domainCapacity = InitialAccountBufferChars;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                char[] nameBuffer = new char[nameCapacity];
                char[] domainBuffer = new char[domainCapacity];
                uint nameLen = nameCapacity;
                uint domainLen = domainCapacity;

                fixed (char* namePtr = nameBuffer)
                fixed (char* domainPtr = domainBuffer)
                {
                    if (WindowsNativeMethods.LookupAccountSidW(
                        null,
                        sid,
                        (ushort*)namePtr,
                        ref nameLen,
                        (ushort*)domainPtr,
                        ref domainLen,
                        out _))
                    {
                        string name = new(nameBuffer, 0, (int)nameLen);
                        string domain = new(domainBuffer, 0, (int)domainLen);
                        return string.IsNullOrEmpty(domain) ? name : $"{domain}\\{name}";
                    }
                }

                if (Marshal.GetLastPInvokeError() != WindowsNativeMethods.ErrorInsufficientBuffer)
                {
                    return null;
                }

                nameCapacity = Math.Max(nameLen, 1u);
                domainCapacity = Math.Max(domainLen, 1u);
            }

            return null;
        }

        private static string? ConvertSidToString(IntPtr sid)
        {
            if (!WindowsNativeMethods.ConvertSidToStringSidW(sid, out IntPtr sidStringPtr) || sidStringPtr == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(sidStringPtr);
            }
            finally
            {
                WindowsNativeMethods.LocalFree(sidStringPtr);
            }
        }

        private static unsafe string? TryGetProcessCommandLine(SafeWin32Handle processHandle)
        {
            Span<byte> stackBuffer = stackalloc byte[InitialCommandLineBufferBytes];
            fixed (byte* ptr = stackBuffer)
            {
                int status = WindowsNativeMethods.NtQueryInformationProcess(
                    processHandle,
                    WindowsNativeMethods.ProcessCommandLineInformation,
                    ptr,
                    (uint)stackBuffer.Length,
                    out uint requiredLength);

                if (status == WindowsNativeMethods.StatusSuccess)
                {
                    return ExtractUnicodeString(ptr, stackBuffer.Length);
                }

                if (!IsBufferTooSmallStatus(status) || requiredLength <= stackBuffer.Length || requiredLength > MaxCommandLineBufferBytes)
                {
                    return null;
                }

                return QueryCommandLineHeap(processHandle, requiredLength);
            }
        }

        private static unsafe string? QueryCommandLineHeap(SafeWin32Handle processHandle, uint requiredLength)
        {
            byte[] heapBuffer = new byte[requiredLength];
            fixed (byte* heapPtr = heapBuffer)
            {
                int status = WindowsNativeMethods.NtQueryInformationProcess(
                    processHandle,
                    WindowsNativeMethods.ProcessCommandLineInformation,
                    heapPtr,
                    requiredLength,
                    out _);

                return status == WindowsNativeMethods.StatusSuccess
                    ? ExtractUnicodeString(heapPtr, heapBuffer.Length)
                    : null;
            }
        }

        private static unsafe string? ExtractUnicodeString(byte* buffer, int bufferLength)
        {
            if (bufferLength < sizeof(UNICODE_STRING))
            {
                return null;
            }

            UNICODE_STRING unicodeString = *(UNICODE_STRING*)buffer;
            if (unicodeString.Buffer == IntPtr.Zero || unicodeString.Length == 0 || (unicodeString.Length & 1) != 0)
            {
                return null;
            }

            nuint start = (nuint)buffer;
            nuint end = start + (nuint)bufferLength;
            nuint strStart = (nuint)unicodeString.Buffer;
            if (strStart < start || strStart > end || (nuint)unicodeString.Length > end - strStart)
            {
                return null;
            }

            return new string((char*)unicodeString.Buffer, 0, unicodeString.Length / sizeof(char));
        }

        private static bool IsBufferTooSmallStatus(int status) =>
            status == WindowsNativeMethods.StatusInfoLengthMismatch
            || status == WindowsNativeMethods.StatusBufferTooSmall
            || status == WindowsNativeMethods.StatusBufferOverflow;

        private static bool HasKernel32Export(string exportName)
        {
            if (!NativeLibrary.TryLoad("kernel32.dll", out nint handle))
            {
                return false;
            }

            try
            {
                return NativeLibrary.TryGetExport(handle, exportName, out _);
            }
            finally
            {
                NativeLibrary.Free(handle);
            }
        }

        internal static string? MapMachineArchitecture(ushort machine) => machine switch
        {
            WindowsNativeMethods.ImageFileMachineI386 => "x86",
            WindowsNativeMethods.ImageFileMachineAmd64 => "x64",
            WindowsNativeMethods.ImageFileMachineArm64 => "arm64",
            WindowsNativeMethods.ImageFileMachineArm or WindowsNativeMethods.ImageFileMachineArmNt => "arm",
            WindowsNativeMethods.ImageFileMachineIa64 => "ia64",
            _ => null,
        };

        internal static string MapOsArchitecture(Architecture arch) => arch switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            _ => arch.ToString().ToLowerInvariant(),
        };
    }
}
