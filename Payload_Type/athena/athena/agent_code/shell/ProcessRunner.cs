using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Agent
{
    public class ProcessRunner
    {
        private Process process;
        private string task_id;
        private IMessageManager messageManager;
        public ProcessRunner(string command, string task_id, IMessageManager messageManager) {
            this.messageManager = messageManager;
            this.task_id = task_id;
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
                    this.process.Dispose();
                    return false;
                }
                this.process.BeginErrorReadLine();
                this.process.BeginOutputReadLine();
                return true;
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    user_output = $"Failed to start shell: {e.Message}",
                    task_id = this.task_id,
                    completed = true,
                    status = "error"
                });
                this.process.Dispose();
                return false;
            }
        }

        public void Stop()
        {
            try
            {
                if (!this.process.HasExited)
                {
                    this.process.Kill(true);
                }
            }
            catch
            {
            }
            finally
            {
                this.process.Dispose();
            }
        }

        private void Process_Exited(object? sender, EventArgs e)
        {
            int exitCode = 0;
            try
            {
                exitCode = this.process.ExitCode;
            }
            catch
            {
            }

            this.messageManager.AddTaskResponse(new TaskResponse()
            {
                user_output = Environment.NewLine + "Process Finished.",
                task_id = this.task_id,
                completed = true,
                status = exitCode == 0 ? "success" : "error"
            });

            this.process.Dispose();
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
