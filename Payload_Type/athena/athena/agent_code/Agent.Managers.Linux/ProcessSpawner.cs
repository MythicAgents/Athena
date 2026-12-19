using Agent.Interfaces;
using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.Diagnostics;
using Agent.Models;

namespace Agent.Utilities
{
    public class ProcessSpawner : ISpawner
    {
        private readonly IMessageManager messageManager;
        private readonly ILogger logger;
        private readonly ConcurrentDictionary<string, Process> processes = new();

        public ProcessSpawner(IMessageManager messageManager, ILogger logger)
        {
            this.messageManager = messageManager;
            this.logger = logger;
        }

        public Task<bool> Spawn(SpawnOptions opts)
        {
            string[] parts = Misc.SplitCommandLine(opts.commandline);
            if (parts.Length == 0)
            {
                logger?.Debug("Command line cannot be empty.");
                return Task.FromResult(false);
            }

            string executableName = parts[0];
            string arguments = parts.Length > 1 ? string.Join(" ", parts[1..]) : string.Empty;

            ProcessStartInfo pInfo = new ProcessStartInfo
            {
                FileName = executableName,
                Arguments = arguments
            };

            bool captureOutput = opts.output && !opts.suspended;

            if (captureOutput)
            {
                pInfo.RedirectStandardOutput = true;
                pInfo.RedirectStandardError = true;
                pInfo.UseShellExecute = false;
            }

            Process proc = new Process()
            {
                StartInfo = pInfo,
                EnableRaisingEvents = false
            };

            if (captureOutput)
            {
                proc.OutputDataReceived += (sender, args) =>
                {
                    if (args.Data is not null)
                    {
                        messageManager.WriteNdJson(
                            opts.task_id,
                            new StreamOutputChunk { Stream = "stdout", Text = args.Data + Environment.NewLine },
                            StructuredOutputJsonContext.Default.StreamOutputChunk);
                    }
                };
                proc.ErrorDataReceived += (sender, args) =>
                {
                    if (args.Data is not null)
                    {
                        messageManager.WriteNdJson(
                            opts.task_id,
                            new StreamOutputChunk { Stream = "stderr", Text = args.Data + Environment.NewLine },
                            StructuredOutputJsonContext.Default.StreamOutputChunk);
                    }
                };
            }

            proc.Exited += (sender, args) =>
            {
                if (captureOutput)
                {
                    try
                    {
                        proc.WaitForExit();
                        messageManager.WriteComplete(opts.task_id);
                    }
                    catch (Exception ex)
                    {
                        messageManager.WriteNdJsonError(opts.task_id, ex.Message, "process_output_error", completed: true);
                    }
                }

                if (this.processes.TryRemove(opts.task_id, out var exitedProc))
                {
                    exitedProc.Dispose();
                }
                else
                {
                    proc.Dispose();
                }
            };

            try
            {
                if (!proc.Start())
                {
                    logger?.Debug("Failed to start process.");
                    proc.Dispose();
                    return Task.FromResult(false);
                }

                this.processes.AddOrUpdate(opts.task_id, proc, (_, existing) =>
                {
                    existing.Dispose();
                    return proc;
                });

                if (captureOutput)
                {
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                }

                proc.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                this.processes.TryRemove(opts.task_id, out _);
                proc.Dispose();
                logger?.Debug($"Failed to start process: {ex.Message}");
                return Task.FromResult(false);
            }

            return Task.FromResult(true);
        }

        public bool TryGetHandle(string task_id, out SafeProcessHandle? handle)
        {
            handle = null;
            if (!this.processes.TryGetValue(task_id, out var proc))
            {
                return false;
            }

            try
            {
                if (proc.HasExited)
                {
                    return false;
                }

                handle = proc.SafeHandle;
                return !handle.IsInvalid && !handle.IsClosed;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return false;
            }
        }
    }
}
