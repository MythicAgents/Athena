using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System;
using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Threading;

namespace Agent
{
    internal sealed class ShellExitOutput
    {
        [JsonPropertyName("shell")]
        public string Shell { get; set; } = string.Empty;

        [JsonPropertyName("exited")]
        public bool Exited { get; set; }

        [JsonPropertyName("exit_code")]
        public int ExitCode { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ShellExitOutput))]
    internal partial class ShellJsonContext : JsonSerializerContext
    {
    }

    public class ProcessRunner
    {
        private readonly Process process;
        private readonly string command;
        private readonly string task_id;
        private readonly IMessageManager messageManager;
        private readonly Action<string>? onExit;
        private int _exitedEmitted;
        private int _stopping;
        private int _disposed;

        public ProcessRunner(string command, string task_id, IMessageManager messageManager, Action<string>? onExit = null)
        {
            this.command = command;
            this.messageManager = messageManager;
            this.task_id = task_id;
            this.onExit = onExit;
            process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = command,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    Arguments = ""
                }
            };
        }

        public bool Start()
        {
            try
            {
                this.process.EnableRaisingEvents = true;
                this.process.ErrorDataReceived += (sender, errorLine) =>
                {
                    if (errorLine.Data is not null)
                        messageManager.AddInteractMessage(new InteractMessage()
                        {
                            data = Misc.Base64Encode(errorLine.Data + Environment.NewLine),
                            task_id = task_id,
                            message_type = InteractiveMessageType.Output
                        });
                };
                this.process.OutputDataReceived += (sender, outputLine) =>
                {
                    if (outputLine.Data is not null)
                        messageManager.AddInteractMessage(new InteractMessage()
                        {
                            data = Misc.Base64Encode(outputLine.Data + Environment.NewLine),
                            task_id = task_id,
                            message_type = InteractiveMessageType.Output
                        });
                };
                this.process.Exited += Process_Exited;
                if (!this.process.Start())
                {
                    messageManager.WriteError(this.task_id, $"Failed to start shell '{this.command}'.", "shell_start_error");
                    this.process.Dispose();
                    return false;
                }
                this.process.BeginErrorReadLine();
                this.process.BeginOutputReadLine();
                return true;
            }
            catch (Exception e)
            {
                messageManager.WriteError(this.task_id, $"Failed to start shell: {e.Message}", "shell_start_error");
                this.process.Dispose();
                return false;
            }
        }

        public void Stop()
        {
            Interlocked.Exchange(ref _stopping, 1);
            int exitCode = 0;
            try
            {
                if (!this.process.HasExited)
                {
                    this.process.Kill(true);
                }

                this.process.WaitForExit(1000);
                if (this.process.HasExited)
                {
                    exitCode = this.process.ExitCode;
                }
            }
            catch
            {
            }
            finally
            {
                EmitExit(exitCode);
                DisposeProcess();
            }
        }

        private void Process_Exited(object? sender, EventArgs e)
        {
            bool isStopping = Volatile.Read(ref _stopping) != 0;
            int exitCode = 0;
            try
            {
                if (!isStopping)
                {
                    this.process.WaitForExit();
                }

                exitCode = this.process.ExitCode;
            }
            catch
            {
            }

            EmitExit(exitCode);
            if (Volatile.Read(ref _stopping) == 0)
            {
                DisposeProcess();
            }
        }

        private void EmitExit(int exitCode)
        {
            if (Interlocked.Exchange(ref _exitedEmitted, 1) != 0)
            {
                return;
            }

            this.onExit?.Invoke(this.task_id);
            this.messageManager.WriteJson(
                this.task_id,
                new ShellExitOutput
                {
                    Shell = this.command,
                    Exited = true,
                    ExitCode = exitCode,
                },
                ShellJsonContext.Default.ShellExitOutput,
                completed: true,
                status: exitCode == 0 ? "success" : "error");
        }

        private void DisposeProcess()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    this.process.Dispose();
                }
                catch
                {
                }
            }
        }

        public void Write(byte[] input)
        {
            try
            {
                process.StandardInput.BaseStream.Write(input, 0, input.Length);
                process.StandardInput.BaseStream.Flush();
            }
            catch
            {
            }
        }
        public void Write(string input)
        {
            try
            {
                process.StandardInput.WriteLine(input);
                process.StandardInput.Flush();
            }
            catch
            {
            }
        }
        public void Write(byte input)
        {
            try
            {
                process.StandardInput.BaseStream.WriteByte(input);
                process.StandardInput.BaseStream.Flush();
            }
            catch
            {
            }
        }

    }
}
