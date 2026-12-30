using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent.ShellInternal
{
    internal sealed class ShellSessionRunner
    {
        private readonly ShellStartOptions _options;
        private readonly string _taskId;
        private readonly IMessageManager _messageManager;
        private readonly ITokenManager? _tokenManager;
        private readonly Func<ShellStartOptions, IShellSessionBackend>? _backendFactory;
        private readonly Func<ShellStartOptions, IShellSessionBackend>? _fallbackFactory;
        private readonly Action<string>? _onExit;
        private readonly CancellationToken _cancellationToken;

        private IShellSessionBackend? _backend;
        private CancellationTokenRegistration _cancelRegistration;
        private int _exitedEmitted;
        private int _stopping;
        private int _disposed;
        private readonly object _lifecycleLock = new();

        public ShellSessionRunner(
            ShellStartOptions options,
            string taskId,
            IMessageManager messageManager,
            ITokenManager? tokenManager,
            Action<string>? onExit = null,
            CancellationToken cancellationToken = default,
            Func<ShellStartOptions, IShellSessionBackend>? backendFactory = null,
            Func<ShellStartOptions, IShellSessionBackend>? fallbackFactory = null)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            _options = options;
            _taskId = taskId;
            _messageManager = messageManager;
            _tokenManager = tokenManager;
            _onExit = onExit;
            _cancellationToken = cancellationToken;
            _backendFactory = backendFactory;
            _fallbackFactory = fallbackFactory;
        }

        public bool Start()
        {
            IShellSessionBackend? backend = null;
            try
            {
                lock (_lifecycleLock)
                {
                    if (Volatile.Read(ref _stopping) != 0)
                    {
                        // Stop() already ran (e.g. an early Interact(Exit) won the
                        // startup race): do not spawn an untracked child.
                        return false;
                    }

                    backend = CreatePrimaryBackend();
                    try
                    {
                        _backend = backend;
                        backend.Start(EmitOutput, HandleBackendExited);
                    }
                    catch (PtyUnavailableException)
                    {
                        DisposeBackend(backend);
                        backend = CreateFallbackBackend();
                        _backend = backend;
                        backend.Start(EmitOutput, HandleBackendExited);
                    }

                    // Emit the start event and register cancellation while holding the
                    // lock: HandleBackendExited cannot run until Start() finishes, so a
                    // fast-exiting backend can no longer complete the task before the
                    // WriteEvent lands or the registration leaks.
                    int pid = backend.ProcessId;
                    _messageManager.WriteEvent(
                        _taskId,
                        "pc",
                        pid > 0 ? $"{_options.Command} (PID: {pid})" : _options.Command);

                    if (_cancellationToken.CanBeCanceled)
                    {
                        // Deferred: a pre-canceled token invokes the callback
                        // synchronously, and a direct Stop() call would re-enter
                        // _lifecycleLock and deadlock.
                        _cancelRegistration = _cancellationToken.Register(
                            static state => Task.Run(((ShellSessionRunner)state!).Stop),
                            this);

                        if (Volatile.Read(ref _exitedEmitted) != 0)
                        {
                            // The backend already exited during startup.
                            _cancelRegistration.Dispose();
                        }
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                _backend = null;
                if (backend is not null)
                {
                    DisposeBackend(backend);
                }

                _messageManager.Write($"Failed to start shell: {ex.Message}", _taskId, true, "error");
                return false;
            }
        }

        public void WriteInput(ReadOnlySpan<byte> data)
        {
            IShellSessionBackend? backend = Volatile.Read(ref _backend);
            if (backend is null || data.IsEmpty)
            {
                return;
            }

            byte[] normalized = PtyStreamHelpers.NormalizeInput(data, backend.IsPty, OperatingSystem.IsWindows());
            if (normalized.Length == 0)
            {
                return;
            }

            backend.Write(normalized);
        }

        public void WriteControlByte(byte controlByte)
        {
            IShellSessionBackend? backend = Volatile.Read(ref _backend);
            if (backend is null)
            {
                return;
            }

            Span<byte> buffer = stackalloc byte[1] { controlByte };
            backend.Write(buffer);
        }

        public void Stop()
        {
            IShellSessionBackend? backend;
            lock (_lifecycleLock)
            {
                if (Interlocked.Exchange(ref _stopping, 1) != 0)
                {
                    // Another Stop() is already completing the teardown.
                    return;
                }

                backend = Volatile.Read(ref _backend);
            }

            // Backend teardown runs WITHOUT _lifecycleLock: the exit callback needs
            // that lock, and backends wait (bounded) on their waiter tasks, which is
            // exactly the thread that invokes the callback. Holding the lock here
            // would stall the callback until those waits time out.
            int exitCode = 0;
            try
            {
                if (backend is not null)
                {
                    exitCode = backend.Stop();
                }
            }
            catch
            {
            }

            lock (_lifecycleLock)
            {
                try
                {
                    EmitExit(exitCode);
                }
                finally
                {
                    DisposeSession();
                }
            }
        }

        private IShellSessionBackend CreatePrimaryBackend()
        {
            if (_backendFactory is not null)
            {
                return _backendFactory(_options);
            }

            return OperatingSystem.IsWindows()
                ? new WindowsConPtyBackend(_options, _tokenManager)
                : new PosixPtyBackend(_options);
        }

        private IShellSessionBackend CreateFallbackBackend()
        {
            return _fallbackFactory is not null
                ? _fallbackFactory(_options)
                : new PipeShellBackend(_options);
        }

        private void EmitOutput(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return;
            }

            _messageManager.AddInteractMessage(new InteractMessage
            {
                data = Convert.ToBase64String(data),
                task_id = _taskId,
                message_type = InteractiveMessageType.Output,
            });
        }

        private void HandleBackendExited(int exitCode)
        {
            lock (_lifecycleLock)
            {
                EmitExit(exitCode);
            }

            if (Volatile.Read(ref _stopping) == 0)
            {
                DisposeSession();
            }
        }

        private void EmitExit(int exitCode)
        {
            if (Interlocked.Exchange(ref _exitedEmitted, 1) != 0)
            {
                return;
            }

            try
            {
                _cancelRegistration.Dispose();
            }
            catch
            {
            }

            _onExit?.Invoke(_taskId);
            _messageManager.AddInteractMessage(new InteractMessage
            {
                data = Misc.Base64Encode($"Shell '{_options.Command}' exited (exit code: {exitCode})." + Environment.NewLine),
                task_id = _taskId,
                message_type = InteractiveMessageType.Exit,
            });
            _messageManager.WriteComplete(_taskId, exitCode == 0 ? "success" : "error");
        }

        private void DisposeSession()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _cancelRegistration.Dispose();
            }
            catch
            {
            }

            IShellSessionBackend? backend = Interlocked.Exchange(ref _backend, null);
            if (backend is not null)
            {
                DisposeBackend(backend);
            }
        }

        private static void DisposeBackend(IShellSessionBackend backend)
        {
            try
            {
                backend.Dispose();
            }
            catch
            {
            }
        }
    }
}
