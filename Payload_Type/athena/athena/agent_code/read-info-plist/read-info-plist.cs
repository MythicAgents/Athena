using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class ReadInfoPlistOutput
    {
        [JsonPropertyName("pid")]
        public int Pid { get; set; }

        [JsonPropertyName("process_path")]
        public string ProcessPath { get; set; } = string.Empty;

        [JsonPropertyName("info_plist_path")]
        public string InfoPlistPath { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ReadInfoPlistOutput))]
    internal partial class ReadInfoPlistOutputJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "read-info-plist";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public async Task Execute(ServerJob job)
        {
            if (!TryParsePid(job.task.parameters, out int pid, out string parseError))
            {
                messageManager.WriteError(job.task.id, parseError, "invalid_arguments");
                return;
            }

            try
            {
                string? processPath = GetProcessPath(pid);
                if (string.IsNullOrEmpty(processPath))
                {
                    messageManager.WriteError(job.task.id, $"Failed to resolve process path for PID {pid}.", "process_not_found");
                    return;
                }

                string infoPlistPath = Path.Combine(processPath, "../", "../", "../", "Contents", "Info.plist");
                if (!File.Exists(infoPlistPath))
                {
                    messageManager.WriteError(job.task.id, "Info.plist file does not exist.", "not_found");
                    return;
                }

                string content = File.ReadAllText(infoPlistPath);
                messageManager.WriteJson(
                    job.task.id,
                    new ReadInfoPlistOutput
                    {
                        Pid = pid,
                        ProcessPath = processPath,
                        InfoPlistPath = infoPlistPath,
                        Content = content,
                    },
                    ReadInfoPlistOutputJsonContext.Default.ReadInfoPlistOutput);
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Error reading Info.plist: {ex.Message}", "read_failed");
            }
        }

        private static bool TryParsePid(string? parameters, out int pid, out string error)
        {
            pid = 0;
            error = string.Empty;

            Dictionary<string, string>? args;
            try
            {
                args = Misc.ConvertJsonStringToDict(parameters ?? string.Empty);
            }
            catch (Exception ex)
            {
                error = $"Failed to parse arguments: {ex.Message}";
                return false;
            }

            if (args is null || !args.TryGetValue("pid", out string? pidValue) || !int.TryParse(pidValue, out pid))
            {
                error = "Invalid or missing 'pid' argument.";
                return false;
            }

            return true;
        }

        private static string? GetProcessPath(int pid)
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                buffer = Marshal.AllocHGlobal(Native.PROC_PIDPATHINFO_MAXSIZE);
                int length = Native.proc_pidpath(pid, buffer, Native.PROC_PIDPATHINFO_MAXSIZE);
                return length > 0 ? Marshal.PtrToStringAnsi(buffer, length) : null;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
    }
}
