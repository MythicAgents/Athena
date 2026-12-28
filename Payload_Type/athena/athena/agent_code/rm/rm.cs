using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using rm;

namespace Agent
{
    internal sealed class RmOutput
    {
        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("removed")]
        public bool Removed { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(RmOutput))]
    internal partial class RmJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "rm";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            RmArgs? args;
            try
            {
                args = WireJson.Deserialize<RmArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            string message = string.Empty;
            if (args is null || !args.Validate(out message))
            {
                string errorText = string.IsNullOrEmpty(message) ? "Invalid parameters." : message;
                string code = errorText.StartsWith("Path doesn't exist", StringComparison.OrdinalIgnoreCase)
                    ? "not_found"
                    : "invalid_arguments";
                _messageManager.WriteError(job.task.id, errorText, code);
                return Task.CompletedTask;
            }

            try
            {
                FileAttributes attr = File.GetAttributes(args.path);
                if (attr.HasFlag(FileAttributes.Directory))
                {
                    Directory.Delete(args.path, true);
                }
                else
                {
                    File.Delete(args.path);
                }

                bool isRemote = PathHelper.IsRemoteWindowsHost(args.host);
                string resolvedHost = isRemote
                    ? args.host.Trim().TrimStart('\\')
                    : Dns.GetHostName();
                string reportedPath = isRemote
                    ? StripUncHostPrefix(args.path, resolvedHost)
                    : Path.GetFullPath(args.path);

                string userOutputJson = JsonSerializer.Serialize(
                    new RmOutput
                    {
                        Path = reportedPath,
                        Host = resolvedHost,
                        Removed = true,
                    },
                    RmJsonContext.Default.RmOutput);

                _messageManager.AddTaskResponse(new FileDeletedTaskResponse
                {
                    task_id = job.task.id,
                    user_output = userOutputJson,
                    completed = true,
                    process_response = MessageManagerExtensions.CreateEventMap(
                        "fd",
                        reportedPath,
                        isRemote ? resolvedHost : null),
                    removed_files = new List<DeletedFile>
                    {
                        new DeletedFile
                        {
                            host = resolvedHost,
                            path = reportedPath,
                        }
                    },
                });
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "rm_error");
            }

            return Task.CompletedTask;
        }

        private static string StripUncHostPrefix(string fullUncPath, string host)
        {
            string prefix = @"\\" + host + @"\";
            if (fullUncPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return fullUncPath.Substring(prefix.Length);
            }

            return fullUncPath;
        }
    }
}
