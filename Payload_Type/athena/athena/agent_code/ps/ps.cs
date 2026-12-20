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
                if (!TryCollectProcesses(out List<ServerProcessInfo> processes, out string error))
                {
                    _messageManager.WriteError(job.task.id, error, "ps_error");
                    return Task.CompletedTask;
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

        private static bool TryCollectProcesses(out List<ServerProcessInfo> processes, out string error)
        {
            error = string.Empty;

            if (OperatingSystem.IsWindows())
            {
                return ProcessHelper.TryGetProcessesWithParent(out processes, out error);
            }

            if (OperatingSystem.IsLinux())
            {
                return LinuxProcessHelper.TryGetProcesses(out processes, out error);
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacOsProcessHelper.TryGetProcesses(out processes, out error);
            }

            processes = ConvertProcessToServerProcess(Process.GetProcesses());
            return true;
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

        internal static List<ServerProcessInfo> ConvertProcessToServerProcess(Process[] procs)
        {
            var processes = new List<ServerProcessInfo>(procs.Length);

            try
            {
                foreach (Process proc in procs)
                {
                    ServerProcessInfo? info = TryConvertProcess(proc);
                    if (info is not null)
                    {
                        processes.Add(info);
                    }
                }
            }
            finally
            {
                foreach (Process proc in procs)
                {
                    proc.Dispose();
                }
            }

            return processes;
        }

        private static ServerProcessInfo? TryConvertProcess(Process proc)
        {
            int pid;
            string name;
            try
            {
                pid = proc.Id;
                name = proc.ProcessName;
            }
            catch
            {
                return null;
            }

            return new ServerProcessInfo
            {
                process_id = pid,
                name = name,
                description = TryReadValue(() => proc.MainWindowTitle) ?? string.Empty,
                bin_path = TryReadValue(() => proc.MainModule?.FileName),
                start_time = TryReadStartTimeMs(proc),
            };
        }

        private static string? TryReadValue(Func<string?> getter)
        {
            try
            {
                return getter();
            }
            catch
            {
                return null;
            }
        }

        private static long TryReadStartTimeMs(Process proc)
        {
            try
            {
                return new DateTimeOffset(proc.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
            }
            catch
            {
                return 0;
            }
        }
    }
}
