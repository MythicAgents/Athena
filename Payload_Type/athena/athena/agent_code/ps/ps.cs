using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class PsProcessOutput
    {
        [JsonPropertyName("process_id")]
        public int ProcessId { get; set; }

        [JsonPropertyName("parent_process_id")]
        public int ParentProcessId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("architecture")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Architecture { get; set; }

        [JsonPropertyName("user")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? User { get; set; }

        [JsonPropertyName("bin_path")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? BinPath { get; set; }

        [JsonPropertyName("command_line")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CommandLine { get; set; }

        [JsonPropertyName("start_time")]
        public long StartTime { get; set; }

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("signer")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Signer { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<PsProcessOutput>))]
    internal partial class PsJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "ps";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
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
                        _messageManager.WriteError(job.task.id, error, "ps_error");
                        return Task.CompletedTask;
                    }
                }
                else
                {
                    processes.AddRange(ConvertProcessToServerProcess(Process.GetProcesses()));
                }

                string serialized = JsonSerializer.Serialize(
                    MapProcessOutputs(processes),
                    PsJsonContext.Default.ListPsProcessOutput);

                _messageManager.AddTaskResponse(new ProcessTaskResponse
                {
                    task_id = job.task.id,
                    completed = true,
                    user_output = serialized,
                    processes = processes,
                });
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "ps_error");
            }

            return Task.CompletedTask;
        }

        private static List<PsProcessOutput> MapProcessOutputs(List<ServerProcessInfo> processes)
        {
            var result = new List<PsProcessOutput>(processes.Count);
            foreach (ServerProcessInfo proc in processes)
            {
                result.Add(new PsProcessOutput
                {
                    ProcessId = proc.process_id,
                    ParentProcessId = proc.parent_process_id,
                    Name = proc.name ?? string.Empty,
                    Architecture = proc.architecture,
                    User = proc.user,
                    BinPath = proc.bin_path,
                    CommandLine = proc.command_line,
                    StartTime = proc.start_time,
                    Description = proc.description ?? string.Empty,
                    Signer = proc.signer,
                });
            }

            return result;
        }

        private static List<ServerProcessInfo> ConvertProcessToServerProcess(Process[] procs)
        {
            var processes = new List<ServerProcessInfo>(procs.Length);

            foreach (Process proc in procs)
            {
                using (proc)
                {
                    try
                    {
                        processes.Add(new ServerProcessInfo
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
                        processes.Add(new ServerProcessInfo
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
