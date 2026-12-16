using System.Diagnostics;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "ps";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }
        public Task Execute(ServerJob job)
        {
            try
            {
                List<ServerProcessInfo> processes = new List<ServerProcessInfo>();

                if (OperatingSystem.IsWindows())
                {
                    if (!ProcessHelper.TryGetProcessesWithParent(out processes, out string error))
                    {
                        messageManager.AddTaskResponse(new ProcessTaskResponse
                        {
                            task_id = job.task.id,
                            completed = true,
                            status = "error",
                            user_output = error,
                            processes = processes
                        });
                        return Task.CompletedTask;
                    }
                }
                else
                {
                    processes.AddRange(convertProcessToServerProcess(Process.GetProcesses()));
                }

                messageManager.AddTaskResponse(new ProcessTaskResponse
                {
                    task_id = job.task.id,
                    completed = true,
                    user_output = "Finished, check process browser for output",
                    processes = processes
                });

            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new ProcessTaskResponse
                {
                    task_id = job.task.id,
                    completed = true,
                    status = "error",
                    user_output = e.ToString(),
                    processes = new List<ServerProcessInfo>()
                });
            }

            return Task.CompletedTask;
        }

        private List<ServerProcessInfo> convertProcessToServerProcess(Process[] procs)
        {
            List<ServerProcessInfo> processes = new List<ServerProcessInfo>();

            foreach (var proc in procs)
            {
                using (proc)
                {
                    try
                    {
                        processes.Add(new ServerProcessInfo()
                        {
                            process_id = proc.Id,
                            name = proc.ProcessName,
                            description = proc.MainWindowTitle,
                            bin_path = proc.MainModule?.FileName,
                            start_time = new DateTimeOffset(proc.StartTime).ToUnixTimeMilliseconds(),
                        });
                    }
                    catch
                    {
                        processes.Add(new ServerProcessInfo()
                        {
                            process_id = proc.Id,
                            name = proc.ProcessName,
                            description = string.Empty,
                        });
                    }
                }
            }

            return processes;
        }
    }
}
