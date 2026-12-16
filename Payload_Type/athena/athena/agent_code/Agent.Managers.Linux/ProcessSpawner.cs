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
        private readonly ConcurrentDictionary<string, Process> processes = new();

        public ProcessSpawner(IMessageManager messageManager)
        {
            this.messageManager = messageManager;
        }

        public Task<bool> Spawn(SpawnOptions opts)
        {
            string[] parts = Misc.SplitCommandLine(opts.commandline);
            if (parts.Length == 0)
            {
                messageManager.WriteLine("Command line cannot be empty.", opts.task_id, true, "error");
                return Task.FromResult(false);
            }

            string executableName = parts[0];
            string arguments = parts.Length > 1 ? string.Join(" ", parts[1..]) : string.Empty;

            ProcessStartInfo pInfo = new ProcessStartInfo
            {
                FileName = executableName,
                Arguments = arguments
            };

            if (opts.output)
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

            if (opts.output)
            {
                proc.OutputDataReceived += (sender, args) =>
                {
                    if (args.Data is not null)
                    {
                        messageManager.WriteLine(args.Data, opts.task_id, false);
                    }
                };
                proc.ErrorDataReceived += (sender, args) =>
                {
                    if (args.Data is not null)
                    {
                        messageManager.WriteLine(args.Data, opts.task_id, false, "error");
                    }
                };
            }

            proc.Exited += (sender, args) =>
            {
                if (opts.output)
                {
                    try
                    {
                        proc.WaitForExit();
                    }
                    catch
                    {
                        // Process may already be disposed or exiting
                    }

                    messageManager.WriteLine("Process Exited.", opts.task_id, true);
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
                    messageManager.WriteLine("Failed to start process.", opts.task_id, true, "error");
                    proc.Dispose();
                    return Task.FromResult(false);
                }

                this.processes.AddOrUpdate(opts.task_id, proc, (_, existing) =>
                {
                    existing.Dispose();
                    return proc;
                });

                if (opts.output)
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
                messageManager.WriteLine($"Failed to start process: {ex.Message}", opts.task_id, true, "error");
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
