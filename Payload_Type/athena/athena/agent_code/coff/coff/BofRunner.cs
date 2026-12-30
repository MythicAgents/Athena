#define _AMD64
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Agent.Utilities;
using Invoker.Dynamic;

namespace Agent
{
    class BofRunner : IDisposable
    {
        private const string BeaconFuncsResourceName = "coff.coff.beacon_funcs.x64.o";
        private const uint DefaultTimeoutSeconds = 60;
        private const uint MaxTimeoutSeconds = int.MaxValue / 1000;
        private const int DefaultOutputPollMs = 100;
        private const int StopPollSliceMs = 50;
        private const int DefaultStopGraceMs = 5000;
        private const uint TerminateWaitMs = 1000;

        private readonly Action? _onWakeup;
        private Coff? beacon_helper;
        private Coff? bof;
        private AsyncBofContext? _asyncContext;
        private IAT? iat;
        private bool disposed;
        private bool cleanupDeferred;
        private readonly object _asyncOutputLock = new();

        // Runners whose BOF thread was abandoned (still executing) stay rooted here:
        // their native images and registered async delegates must outlive the
        // uncooperative thread that may still call into them.
        private static readonly object abandonedRunnersLock = new();
        private static readonly List<BofRunner> abandonedRunners = new();

        public IntPtr entry_point;
        public Dictionary<string, string> parsed_args;
        public bool IsAsync { get; private set; }
        internal int StopGraceMs { get; set; } = DefaultStopGraceMs;

        private delegate uint WfsoDelegate(IntPtr hThread, int timeout);
        private delegate IntPtr CtDelegate(IntPtr lpThreadAttributes, uint dwStackSize, IntPtr lpStartAddress, IntPtr param, uint dwCreationFlags, IntPtr lpThreadId);
        private delegate bool GecDelegate(IntPtr hThread, out int lpExitCode);
        private delegate bool ChDelegate(IntPtr hObject);

        public BofRunner(Dictionary<string, string> parsed_args, Action? onWakeup = null)
        {
            this.parsed_args = parsed_args ?? new Dictionary<string, string>();
            _onWakeup = onWakeup;
        }

        public bool TryInit(out string error)
        {
            this.iat = new IAT();
            if (!this.iat.IsInitialized)
            {
                error = this.iat.LastError ?? "Failed to initialize IAT.";
                return false;
            }

            if (!TryLoadBeaconHelper(out byte[] beaconFuncs, out error) ||
                !Coff.TryLoad(beaconFuncs, this.iat, out this.beacon_helper, out error) ||
                !TryDecodeArguments(out byte[] serializedArgs, out error) ||
                !this.beacon_helper.TryResolveHelpers(serializedArgs, false, out this.entry_point, out error))
            {
                return false;
            }

            _asyncContext = new AsyncBofContext(_onWakeup);
            if (!_asyncContext.TryRegisterAsyncApis(this.iat, out error))
            {
                return false;
            }

            return this.beacon_helper.SetPermissions(out error);
        }

        public bool TryLoadBof(out string error)
        {
            if (this.iat is null || !this.iat.IsInitialized)
            {
                error = "BofRunner is not initialized.";
                return false;
            }

            if (!TryGetRequiredArg("asm", out string asmB64, out error) ||
                !TryGetRequiredArg("functionName", out string functionName, out error) ||
                !TryDecodeBof(asmB64, out byte[] bofBytes, out error) ||
                !Coff.TryLoad(bofBytes, this.iat, out this.bof, out error) ||
                !this.bof.StitchEntry(functionName, out error))
            {
                return false;
            }

            this.IsAsync = IsExplicitAsyncRequested() || this.bof.UsesAsyncApis;
            if (this.IsAsync && (_asyncContext is null || !_asyncContext.TryEnableManagedOutput(this.iat, out error)))
            {
                return false;
            }

            return this.bof.SetPermissions(out error);
        }

        internal string DrainPendingOutput() => _asyncContext?.DrainOutput() ?? string.Empty;

        /// <summary>
        /// Drains pending async output and emits it as one atomic operation. The drain
        /// must happen under the same lock as the emit so a competing wakeup callback
        /// cannot drain newer output and emit it before this chunk.
        /// </summary>
        internal void FlushPendingOutput(Action<string> onOutputChunk)
        {
            lock (_asyncOutputLock)
            {
                EmitIfNotEmpty(onOutputChunk, _asyncContext?.DrainOutput() ?? string.Empty);
            }
        }

        public BofRunnerOutput RunBof(uint timeout, CancellationToken cancellationToken = default)
        {
            if (!TryStartBofThread(out IntPtr hThread, out IntPtr hThreadToken, out string startError))
            {
                return new BofRunnerOutput { Output = startError, ExitCode = -1 };
            }

            var output = new StringBuilder();
            try
            {
                using CancellationTokenRegistration reg = cancellationToken.Register(() => _asyncContext?.SignalStop());
                uint threadTimeout = ResolveTimeoutSeconds(timeout);
                bool finished = WaitForSyncThread(hThread, threadTimeout, output, cancellationToken);
                if (!finished)
                {
                    EnsureThreadStopped(hThread);
                }

                Console.Out.Flush();
                int exitCode = ReadThreadExitCode(hThread);
                if (exitCode < 0)
                {
                    output.AppendLine($"Exited with code: {exitCode}");
                }

                AppendIfNotEmpty(output, ReadHelperGlobalBuffer());
                AppendIfNotEmpty(output, _asyncContext?.DrainOutput());
                return new BofRunnerOutput { Output = output.ToString(), ExitCode = exitCode, Cancelled = cancellationToken.IsCancellationRequested };
            }
            finally
            {
                CleanupRun(hThreadToken, hThread);
            }
        }

        public async Task<BofRunnerOutput> RunBofAsync(Action<string> onOutputChunk, Action? onStarted, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(onOutputChunk);

            // Capture thread impersonation and start the BOF thread synchronously before any await.
            if (!TryStartBofThread(out IntPtr hThread, out IntPtr hThreadToken, out string startError))
            {
                return new BofRunnerOutput { Output = startError, ExitCode = -1, StartFailed = true };
            }

            try
            {
                onStarted?.Invoke();
                using CancellationTokenRegistration reg = cancellationToken.Register(() => _asyncContext?.SignalStop());

                while (!IsThreadSignaled(hThread, 0))
                {
                    FlushAsyncOutput(onOutputChunk);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        await WaitForCooperativeStopAsync(hThread, onOutputChunk).ConfigureAwait(false);
                        break;
                    }

                    await DelayIgnoreCancelAsync(DefaultOutputPollMs, cancellationToken).ConfigureAwait(false);
                }

                Console.Out.Flush();
                int exitCode = ReadThreadExitCode(hThread);
                FlushAsyncOutput(onOutputChunk);
                EmitIfNotEmpty(onOutputChunk, ReadHelperGlobalBuffer());

                return new BofRunnerOutput { ExitCode = exitCode, Cancelled = cancellationToken.IsCancellationRequested };
            }
            finally
            {
                CleanupRun(hThreadToken, hThread);
            }
        }

        public void Dispose()
        {
            if (this.disposed)
            {
                return;
            }

            this.disposed = true;
            if (this.cleanupDeferred)
            {
                // A still-executing BOF thread owns this memory; keep it mapped.
                return;
            }

            ClearMemory();
        }

        private bool TryStartBofThread(out IntPtr hThread, out IntPtr hThreadToken, out string error)
        {
            hThread = IntPtr.Zero;
            hThreadToken = IntPtr.Zero;
            if (!TryCaptureThreadToken(out hThreadToken, out error))
            {
                return false;
            }

            object[] ctParams = { IntPtr.Zero, (uint)0, this.entry_point, IntPtr.Zero, NativeDeclarations.CREATE_SUSPENDED, IntPtr.Zero };
            hThread = Generic.InvokeFunc<IntPtr>(Resolver.GetFunc("ct"), typeof(CtDelegate), ref ctParams);
            if (hThread == IntPtr.Zero)
            {
                error = $"Failed to create BOF thread (Win32 error: {Marshal.GetLastWin32Error()})";
                CloseHandleSafe(hThreadToken);
                hThreadToken = IntPtr.Zero;
                return false;
            }

            if (hThreadToken != IntPtr.Zero && !NativeDeclarations.SetThreadToken(ref hThread, hThreadToken))
            {
                error = $"Failed to apply impersonation token to BOF thread (Win32 error: {Marshal.GetLastWin32Error()})";
                AbortSuspendedThread(hThread, hThreadToken);
                hThread = IntPtr.Zero;
                hThreadToken = IntPtr.Zero;
                return false;
            }

            if (NativeDeclarations.ResumeThread(hThread) == unchecked((uint)-1))
            {
                error = $"Failed to resume BOF thread (Win32 error: {Marshal.GetLastWin32Error()})";
                AbortSuspendedThread(hThread, hThreadToken);
                hThread = IntPtr.Zero;
                hThreadToken = IntPtr.Zero;
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static bool TryCaptureThreadToken(out IntPtr hThreadToken, out string error)
        {
            if (NativeDeclarations.OpenThreadToken(
                    NativeDeclarations.GetCurrentThread(),
                    NativeDeclarations.TOKEN_IMPERSONATE,
                    true,
                    out hThreadToken))
            {
                error = string.Empty;
                return true;
            }

            int tokenErr = Marshal.GetLastWin32Error();
            if (tokenErr == NativeDeclarations.ERROR_NO_TOKEN)
            {
                hThreadToken = IntPtr.Zero;
                error = string.Empty;
                return true;
            }

            hThreadToken = IntPtr.Zero;
            error = $"Failed to open current thread impersonation token (Win32 error: {tokenErr})";
            return false;
        }

        private bool WaitForSyncThread(IntPtr hThread, uint threadTimeout, StringBuilder output, CancellationToken cancellationToken)
        {
            int timeoutMs = (int)(Math.Min(threadTimeout, MaxTimeoutSeconds) * 1000);
            var stopwatch = Stopwatch.StartNew();

            while (true)
            {
                int remainingMs = timeoutMs - (int)stopwatch.ElapsedMilliseconds;
                if (remainingMs <= 0)
                {
                    output.AppendLine($"BOF timed out after {threadTimeout} seconds");
                    return false;
                }

                int sliceMs = Math.Min(remainingMs, StopPollSliceMs);
                if (IsThreadSignaled(hThread, sliceMs))
                {
                    return true;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return WaitSyncForStopGrace(hThread);
                }
            }
        }

        private bool WaitSyncForStopGrace(IntPtr hThread)
        {
            _asyncContext?.SignalStop();
            return IsThreadSignaled(hThread, StopGraceMs);
        }

        private async Task WaitForCooperativeStopAsync(IntPtr hThread, Action<string> onOutputChunk)
        {
            _asyncContext?.SignalStop();
            var stopwatch = Stopwatch.StartNew();
            while (!IsThreadSignaled(hThread, 0))
            {
                FlushAsyncOutput(onOutputChunk);
                if (stopwatch.ElapsedMilliseconds >= StopGraceMs)
                {
                    EnsureThreadStopped(hThread);
                    break;
                }

                await Task.Delay(StopPollSliceMs).ConfigureAwait(false);
            }
        }

        private void FlushAsyncOutput(Action<string> onOutputChunk) => FlushPendingOutput(onOutputChunk);

        private string ReadHelperGlobalBuffer()
        {
            if (this.beacon_helper is null ||
                this.beacon_helper.global_buffer == IntPtr.Zero ||
                this.beacon_helper.global_buffer_size_ptr == IntPtr.Zero)
            {
                return string.Empty;
            }

            IntPtr outputAddr = Marshal.ReadIntPtr(this.beacon_helper.global_buffer);
            int outputSize = Marshal.ReadInt32(this.beacon_helper.global_buffer_size_ptr);
            if (outputAddr == IntPtr.Zero || outputSize <= 0)
            {
                return string.Empty;
            }

            var bytes = new List<byte>();
            for (int i = 0; i < outputSize; i++)
            {
                byte c = Marshal.ReadByte(outputAddr + i);
                if (c == 0)
                {
                    break;
                }

                bytes.Add(c);
            }

            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private uint ResolveTimeoutSeconds(uint timeout)
        {
            uint resolved = timeout > 0 ? timeout : DefaultTimeoutSeconds;
            if (this.parsed_args.TryGetValue("timeout", out string? timeoutStr) &&
                uint.TryParse(timeoutStr, out uint parsedTimeout) &&
                parsedTimeout > 0)
            {
                return parsedTimeout;
            }

            return resolved;
        }

        private bool IsExplicitAsyncRequested()
        {
            if (!this.parsed_args.TryGetValue("async", out string? raw) || string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            return (bool.TryParse(raw, out bool flag) && flag) || raw.Trim() == "1";
        }

        private bool TryGetRequiredArg(string key, out string value, out string error)
        {
            if (this.parsed_args.TryGetValue(key, out string? raw) && !string.IsNullOrEmpty(raw))
            {
                value = raw;
                error = string.Empty;
                return true;
            }

            value = string.Empty;
            error = $"Missing required '{key}' argument.";
            return false;
        }

        private bool TryDecodeArguments(out byte[] serializedArgs, out string error)
        {
            try
            {
                serializedArgs = this.parsed_args.TryGetValue("arguments", out string? rawArgs) && !string.IsNullOrEmpty(rawArgs)
                    ? Misc.Base64DecodeToByteArray(rawArgs)
                    : Array.Empty<byte>();
                error = string.Empty;
                return true;
            }
            catch (Exception e)
            {
                serializedArgs = Array.Empty<byte>();
                error = $"Failed to decode BOF arguments: {e.Message}";
                return false;
            }
        }

        private static bool TryDecodeBof(string asmB64, out byte[] bofBytes, out string error)
        {
            try
            {
                bofBytes = Misc.Base64DecodeToByteArray(asmB64);
                error = string.Empty;
                return true;
            }
            catch (Exception e)
            {
                bofBytes = Array.Empty<byte>();
                error = $"Failed to decode BOF bytes: {e.Message}";
                return false;
            }
        }

        private static bool TryLoadBeaconHelper(out byte[] beaconFuncs, out string error)
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            using Stream? resStream = assembly.GetManifestResourceStream(BeaconFuncsResourceName);
            if (resStream is null)
            {
                beaconFuncs = Array.Empty<byte>();
                error = "Unable to load beacon_funcs resource";
                return false;
            }

            using var ms = new MemoryStream();
            resStream.CopyTo(ms);
            beaconFuncs = ms.ToArray();
            error = string.Empty;
            return true;
        }

        private static bool IsThreadSignaled(IntPtr hThread, int timeoutMs)
        {
            object[] wfsoParams = { hThread, timeoutMs };
            uint resp = Generic.InvokeFunc<uint>(Resolver.GetFunc("wfso"), typeof(WfsoDelegate), ref wfsoParams);
            return resp != (uint)NativeDeclarations.WaitEventEnum.WAIT_TIMEOUT;
        }

        private static bool EnsureThreadStopped(IntPtr hThread)
        {
            if (hThread == IntPtr.Zero || IsThreadSignaled(hThread, 0))
            {
                return true;
            }

            // The BOF thread can be parked anywhere in native code or inside a CLR
            // reverse-P/Invoke (async output callbacks). TerminateThread there
            // corrupts the hosting process — a later Assembly.Load faults with a
            // stack overflow and crashes the agent. Abandon the thread instead:
            // give it one final window to exit cooperatively and report failure so
            // the caller keeps the native images mapped.
            return IsThreadSignaled(hThread, (int)TerminateWaitMs);
        }

        private static void AbortSuspendedThread(IntPtr hThread, IntPtr hThreadToken)
        {
            // This thread never started executing (created suspended; the resume
            // failed or was never reached), so it holds no locks and has no runtime
            // state: terminating it is safe, unlike a running BOF thread.
            if (hThread != IntPtr.Zero && !IsThreadSignaled(hThread, 0))
            {
                NativeDeclarations.TerminateThread(hThread, 1);
                IsThreadSignaled(hThread, (int)TerminateWaitMs);
            }

            CloseHandleSafe(hThreadToken);
            CloseHandleSafe(hThread);
        }

        private static int ReadThreadExitCode(IntPtr hThread)
        {
            object[] gecParams = { hThread, 0 };
            Generic.InvokeFunc<bool>(Resolver.GetFunc("gect"), typeof(GecDelegate), ref gecParams);
            return (int)gecParams[1];
        }

        private static async Task DelayIgnoreCancelAsync(int delayMs, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static void AppendIfNotEmpty(StringBuilder sb, string? text)
        {
            if (!string.IsNullOrEmpty(text))
            {
                sb.AppendLine(text);
            }
        }

        private static void EmitIfNotEmpty(Action<string> onOutputChunk, string? text)
        {
            if (!string.IsNullOrEmpty(text))
            {
                onOutputChunk(text);
            }
        }

        private static void CloseHandleSafe(IntPtr handle)
        {
            if (handle == IntPtr.Zero)
            {
                return;
            }

            object[] chParams = { handle };
            Generic.InvokeFunc<bool>(Resolver.GetFunc("ch"), typeof(ChDelegate), ref chParams);
        }

        private void CleanupRun(IntPtr hThreadToken, IntPtr hThread)
        {
            bool stopped;
            try
            {
                // The BOF thread executes the beacon_funcs/BOF images and async
                // thunks that ClearMemory() releases: it must be confirmed stopped
                // first — including on exception paths — or the process faults.
                stopped = EnsureThreadStopped(hThread);
            }
            finally
            {
                CloseHandleSafe(hThreadToken);
                CloseHandleSafe(hThread);
            }

            if (stopped)
            {
                ClearMemory();
            }
            else
            {
                // The BOF thread is abandoned but still live and may call its async
                // callbacks later: root this runner so its delegates, IAT, and native
                // images stay valid (a deliberate leak) instead of faulting the
                // process, and keep ClearMemory()/Dispose() from releasing them.
                cleanupDeferred = true;
                lock (abandonedRunnersLock)
                {
                    abandonedRunners.Add(this);
                }
            }
        }

        private void ClearMemory()
        {
            _asyncContext?.Dispose();
            _asyncContext = null;
            this.beacon_helper?.Dispose();
            this.bof?.Dispose();
            this.iat?.Clear();
        }
    }

    class BofRunnerOutput
    {
        internal string Output = string.Empty;
        internal int ExitCode;
        internal bool Cancelled;
        internal bool StartFailed;
    }
}
