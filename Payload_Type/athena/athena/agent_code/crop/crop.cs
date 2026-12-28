using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class CropPathOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CropPathOutput))]
    internal partial class CropJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "crop";
        private IAgentConfig config { get; set; }
        private IMessageManager messageManager { get; }
        private ILogger logger { get; set; }
        private ITokenManager tokenManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.config = config;
            this.logger = logger;
            this.tokenManager = tokenManager;
        }

        public Task Execute(ServerJob job)
        {
            Dictionary<string, string> args;
            bool recurse;
            bool clean;
            string targetLocation;
            string targetFilename;
            string targetPath;
            try
            {
                args = Misc.ConvertJsonStringToDict(job.task.parameters);
                recurse = args.TryGetValue("recurse", out string? recurseStr) && bool.Parse(recurseStr);
                clean = args.TryGetValue("clean", out string? cleanStr) && bool.Parse(cleanStr);
                targetLocation = args["targetLocation"];
                targetFilename = args["targetFilename"];
                targetPath = args.TryGetValue("targetPath", out string? rawTargetPath) ? rawTargetPath ?? string.Empty : string.Empty;
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Invalid arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (string.IsNullOrWhiteSpace(targetLocation) || string.IsNullOrWhiteSpace(targetFilename))
            {
                messageManager.WriteError(job.task.id, "targetLocation and targetFilename are required.", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (!clean && string.IsNullOrWhiteSpace(targetPath))
            {
                messageManager.WriteError(job.task.id, "targetPath is required when creating crop files.", "invalid_arguments");
                return Task.CompletedTask;
            }

            string lowerName = targetFilename.ToLowerInvariant();
            bool isLnk = lowerName.EndsWith(".lnk");
            bool isFileCrop = lowerName.EndsWith(".url")
                || lowerName.EndsWith(".library-ms")
                || lowerName.EndsWith(".searchconnector-ms");

            if (!isLnk && !isFileCrop)
            {
                messageManager.WriteError(job.task.id, $"Not a valid file: {targetFilename}", "invalid_file_type");
                return Task.CompletedTask;
            }

            string targetIconValue = string.Empty;
            if (!clean && isLnk)
            {
                if (!args.TryGetValue("targetIcon", out string? targetIcon) || string.IsNullOrEmpty(targetIcon))
                {
                    messageManager.WriteError(job.task.id, "No Target Icon specified", "missing_target_icon");
                    return Task.CompletedTask;
                }

                targetIconValue = targetIcon.Trim();
            }

            var request = new Config
            {
                TargetLocation = targetLocation,
                TargetFilename = targetFilename,
                TargetPath = targetPath,
                TargetIcon = targetIconValue,
                TaskId = job.task.id,
            };

            string action = clean ? "clean" : "create";
            Action<string, Config> createAction = isLnk ? CropHelper.CreateLNKCrop : CropHelper.CreateFileCrop;

            try
            {
                if (recurse || clean)
                {
                    bool walked = Config.TryWalkDirectoryTree(request.TargetLocation, out List<string> folders, (dir, err) =>
                    {
                        EmitResult(job.task.id, action, dir, success: false, error: err);
                    });
                    if (!walked)
                    {
                        messageManager.WriteError(job.task.id, $"Directory does not exist: {request.TargetLocation}", "directory_not_found");
                        return Task.CompletedTask;
                    }

                    foreach (string folder in folders)
                    {
                        string targetFile = Path.Combine(folder, request.TargetFilename);
                        if (clean)
                        {
                            ExecuteClean(job.task.id, targetFile);
                        }
                        else
                        {
                            ExecuteCreate(job.task.id, targetFile, request, createAction);
                        }
                    }
                }
                else
                {
                    string targetFile = Path.Combine(request.TargetLocation, request.TargetFilename);
                    ExecuteCreate(job.task.id, targetFile, request, createAction);
                }

                messageManager.WriteComplete(job.task.id);
            }
            catch (Exception e)
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new ErrorOutput { Error = e.Message, Code = "crop_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: true,
                    status: "error");
            }

            return Task.CompletedTask;
        }

        private void ExecuteCreate(string taskId, string outputPath, Config request, Action<string, Config> creator)
        {
            try
            {
                creator(outputPath, request);
                EmitResult(
                    taskId,
                    "create",
                    outputPath,
                    success: true,
                    error: null,
                    processResponse: MessageManagerExtensions.CreateEventMap("fw", $"{outputPath} ({request.TargetPath})"));
            }
            catch (Exception e)
            {
                EmitResult(taskId, "create", outputPath, success: false, error: e.Message);
            }
        }

        private void ExecuteClean(string taskId, string targetPath)
        {
            if (!File.Exists(targetPath))
            {
                return;
            }

            try
            {
                File.Delete(targetPath);
                EmitResult(
                    taskId,
                    "clean",
                    targetPath,
                    success: true,
                    error: null,
                    processResponse: MessageManagerExtensions.CreateEventMap("fd", targetPath));
            }
            catch (Exception e)
            {
                EmitResult(taskId, "clean", targetPath, success: false, error: e.Message);
            }
        }

        private void EmitResult(
            string taskId,
            string action,
            string path,
            bool success,
            string? error,
            Dictionary<string, string>? processResponse = null)
        {
            messageManager.WriteNdJson(
                taskId,
                new CropPathOutput
                {
                    Action = action,
                    Path = path,
                    Success = success,
                    Error = error,
                },
                CropJsonContext.Default.CropPathOutput,
                processResponse);
        }
    }
}
