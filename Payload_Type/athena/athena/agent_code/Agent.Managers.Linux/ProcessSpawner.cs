using Agent.Interfaces;
using Agent.Models;
using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Agent.Utilities
{
    public class ProcessSpawner : ISpawner, IDisposable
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
            ArgumentNullException.ThrowIfNull(opts);

            string[] parts = ParseCommandLine(opts.commandline);
            if (parts.Length == 0)
            {
                logger?.Debug("Command line cannot be empty.");
                return Task.FromResult(false);
            }

            bool captureOutput = opts.output && !opts.suspended;

            var pInfo = new ProcessStartInfo
            {
                FileName = parts[0],
                UseShellExecute = false,
                RedirectStandardOutput = captureOutput,
                RedirectStandardError = captureOutput
            };

            for (int i = 1; i < parts.Length; i++)
            {
                pInfo.ArgumentList.Add(parts[i]);
            }

            var proc = new Process
            {
                StartInfo = pInfo,
                EnableRaisingEvents = false
            };

            if (captureOutput)
            {
                proc.OutputDataReceived += (_, args) =>
                {
                    if (args.Data is not null)
                    {
                        messageManager.WriteNdJson(
                            opts.task_id,
                            new StreamOutputChunk { Stream = "stdout", Text = args.Data + Environment.NewLine },
                            StructuredOutputJsonContext.Default.StreamOutputChunk);
                    }
                };
                proc.ErrorDataReceived += (_, args) =>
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

            int exitedHandled = 0;

            void HandleProcessExit()
            {
                if (Interlocked.Exchange(ref exitedHandled, 1) != 0)
                {
                    return;
                }

                try
                {
                    if (captureOutput)
                    {
                        try
                        {
                            proc.WaitForExit();
                            messageManager.WriteComplete(opts.task_id);
                        }
                        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                        {
                            messageManager.WriteComplete(opts.task_id);
                        }
                        catch (Exception ex)
                        {
                            messageManager.WriteNdJsonError(opts.task_id, ex.Message, "process_output_error", completed: true);
                        }
                    }

                    this.processes.TryRemove(new KeyValuePair<string, Process>(opts.task_id, proc));
                }
                finally
                {
                    try
                    {
                        proc.Dispose();
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                    {
                    }
                }
            }

            proc.Exited += (_, _) => HandleProcessExit();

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
                try
                {
                    if (Volatile.Read(ref exitedHandled) == 0 && proc.HasExited)
                    {
                        _ = Task.Run(HandleProcessExit);
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
                {
                }
            }
            catch (Exception ex)
            {
                this.processes.TryRemove(new KeyValuePair<string, Process>(opts.task_id, proc));
                proc.Dispose();
                logger?.Debug($"Failed to start process: {ex.Message}");
                return Task.FromResult(false);
            }

            return Task.FromResult(true);
        }

        internal static string[] ParseCommandLine(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
            {
                return Array.Empty<string>();
            }

            var tokens = new List<string>();
            var current = new StringBuilder();
            bool inSingleQuote = false;
            bool inDoubleQuote = false;
            bool tokenStarted = false;

            for (int i = 0; i < commandLine.Length; i++)
            {
                char c = commandLine[i];

                if (inSingleQuote)
                {
                    if (c == '\'')
                    {
                        inSingleQuote = false;
                    }
                    else
                    {
                        current.Append(c);
                    }
                    continue;
                }

                if (inDoubleQuote)
                {
                    if (c == '"')
                    {
                        inDoubleQuote = false;
                    }
                    else if (c == '\\' && i + 1 < commandLine.Length && (commandLine[i + 1] == '"' || commandLine[i + 1] == '\\'))
                    {
                        current.Append(commandLine[++i]);
                    }
                    else
                    {
                        current.Append(c);
                    }
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    if (tokenStarted)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        tokenStarted = false;
                    }
                    continue;
                }

                tokenStarted = true;
                if (c == '\'')
                {
                    inSingleQuote = true;
                }
                else if (c == '"')
                {
                    inDoubleQuote = true;
                }
                else if (c == '\\' && i + 1 < commandLine.Length)
                {
                    current.Append(commandLine[++i]);
                }
                else
                {
                    current.Append(c);
                }
            }

            if (tokenStarted)
            {
                tokens.Add(current.ToString());
            }

            return tokens.ToArray();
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

        public void Dispose()
        {
            foreach (var kvp in this.processes)
            {
                if (this.processes.TryRemove(kvp))
                {
                    kvp.Value.Dispose();
                }
            }
        }
    }
}
