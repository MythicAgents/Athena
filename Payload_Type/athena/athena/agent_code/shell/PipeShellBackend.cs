using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Agent.ShellInternal
{
    internal sealed class PipeShellBackend : IShellSessionBackend
    {
        private const int ReadBufferSize = 4096;
        private const int MaxUtf8CarryBytes = 4;
        private const int StopWaitTimeoutMs = 1000;

        private readonly ShellStartOptions _options;
        private readonly object _writeLock = new();
        private readonly object _outputLock = new();

        private Process? _process;
        private Task? _stdoutTask;
        private Task? _stderrTask;
        private Task? _waiterTask;
        private int _exitCode;
        private int _stopped;
        private int _waiterExited;
        private int _disposed;

        public int ProcessId { get; private set; }
        public bool IsPty => false;

        public PipeShellBackend(ShellStartOptions options)
        {
            _options = options;
        }

        public void Start(Action<ReadOnlySpan<byte>> onOutput, Action<int> onExited)
        {
            ArgumentNullException.ThrowIfNull(onOutput);
            ArgumentNullException.ThrowIfNull(onExited);

            ProcessStartInfo startInfo = BuildStartInfo(_options.Command);
            var process = new Process { StartInfo = startInfo };

            // Running under a task's impersonated identity fails process.Start()
            // (E_ACCESSDENIED / ERROR_DIRECTORY): revert to the process token.
            if (OperatingSystem.IsWindows())
            {
                bool started = false;
                WindowsIdentity.RunImpersonated(SafeAccessTokenHandle.InvalidHandle, () =>
                {
                    started = process.Start();
                });

                if (!started)
                {
                    process.Dispose();
                    throw new InvalidOperationException($"Failed to start shell '{_options.Command}'.");
                }
            }
            else if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException($"Failed to start shell '{_options.Command}'.");
            }

            _process = process;
            try
            {
                ProcessId = process.Id;
            }
            catch
            {
                ProcessId = 0;
            }

            Action<ReadOnlySpan<byte>> syncedOutput = span =>
            {
                lock (_outputLock)
                {
                    onOutput(span);
                }
            };

            _stdoutTask = Task.Run(() => ReadStreamLoopAsync(process.StandardOutput.BaseStream, syncedOutput));
            _stderrTask = Task.Run(() => ReadStreamLoopAsync(process.StandardError.BaseStream, syncedOutput));
            _waiterTask = Task.Run(() => WaitForExitAsync(process, onExited));
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            lock (_writeLock)
            {
                Process? proc = _process;
                if (proc is null)
                {
                    return;
                }

                try
                {
                    Stream stdin = proc.StandardInput.BaseStream;
                    stdin.Write(data);
                    stdin.Flush();
                }
                catch
                {
                }
            }
        }

        public void Resize(short cols, short rows)
        {
        }

        public int Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 1)
            {
                return Volatile.Read(ref _exitCode);
            }

            Process? proc = _process;
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }

                    proc.WaitForExit(StopWaitTimeoutMs);
                    if (proc.HasExited)
                    {
                        Volatile.Write(ref _exitCode, proc.ExitCode);
                    }
                }
                catch
                {
                }
            }

            if (Volatile.Read(ref _waiterExited) == 0)
            {
                // Skip when the waiter already exited (or when we are ON the waiter
                // task via the onExited -> Dispose chain) to avoid self-waiting.
                WaitForTask(_waiterTask, StopWaitTimeoutMs);
            }

            WaitForTask(_stdoutTask, StopWaitTimeoutMs);
            WaitForTask(_stderrTask, StopWaitTimeoutMs);
            return Volatile.Read(ref _exitCode);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Stop();
            Process? proc = Interlocked.Exchange(ref _process, null);
            try
            {
                proc?.Dispose();
            }
            catch
            {
            }
        }

        private static ProcessStartInfo BuildStartInfo(string command)
        {
            var startInfo = new ProcessStartInfo
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            string trimmed = (command ?? string.Empty).Trim();
            if (OperatingSystem.IsWindows())
            {
                if (trimmed.StartsWith('"'))
                {
                    // Quoted executable path with optional trailing arguments, e.g.
                    // "\"C:\Program Files\PowerShell\7\pwsh.exe\" -NoLogo": split at the
                    // closing quote instead of assigning the whole string to FileName.
                    int closeQuote = trimmed.IndexOf('"', 1);
                    if (closeQuote > 1)
                    {
                        startInfo.FileName = trimmed[1..closeQuote];
                        startInfo.Arguments = trimmed[(closeQuote + 1)..].TrimStart();
                        return startInfo;
                    }
                }

                if (File.Exists(trimmed))
                {
                    startInfo.FileName = trimmed;
                    return startInfo;
                }

                int spaceIndex = trimmed.IndexOf(' ');
                if (spaceIndex > 0 && !trimmed.StartsWith('"'))
                {
                    startInfo.FileName = trimmed.Substring(0, spaceIndex);
                    startInfo.Arguments = trimmed.Substring(spaceIndex + 1).TrimStart();
                    return startInfo;
                }

                startInfo.FileName = trimmed;
                return startInfo;
            }

            string[] parts = PtyStreamHelpers.ParsePosixCommandLine(trimmed);
            if (parts.Length == 0)
            {
                throw new ArgumentException("Shell command cannot be empty.");
            }

            startInfo.FileName = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                startInfo.ArgumentList.Add(parts[i]);
            }

            return startInfo;
        }

        private static async Task ReadStreamLoopAsync(Stream stream, Action<ReadOnlySpan<byte>> onOutput)
        {
            byte[] buffer = new byte[ReadBufferSize + MaxUtf8CarryBytes];
            int carry = 0;

            try
            {
                while (true)
                {
                    int bytesRead = await stream.ReadAsync(buffer.AsMemory(carry, ReadBufferSize)).ConfigureAwait(false);
                    if (bytesRead <= 0)
                    {
                        break;
                    }

                    int total = carry + bytesRead;
                    (_, carry) = PtyStreamHelpers.FlushUtf8Chunk(buffer, total, onOutput);
                }

                if (carry > 0)
                {
                    onOutput(buffer.AsSpan(0, carry));
                }
            }
            catch
            {
            }
        }

        private async Task WaitForExitAsync(Process process, Action<int> onExited)
        {
            int exitCode = 0;
            try
            {
                await process.WaitForExitAsync().ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch
            {
            }

            Volatile.Write(ref _exitCode, exitCode);
            Volatile.Write(ref _waiterExited, 1);
            if (_stdoutTask is not null)
            {
                try { await _stdoutTask.ConfigureAwait(false); } catch { }
            }

            if (_stderrTask is not null)
            {
                try { await _stderrTask.ConfigureAwait(false); } catch { }
            }

            onExited(exitCode);
        }

        private static void WaitForTask(Task? task, int timeoutMs)
        {
            if (task is null)
            {
                return;
            }

            try
            {
                task.Wait(timeoutMs);
            }
            catch
            {
            }
        }
    }
}
