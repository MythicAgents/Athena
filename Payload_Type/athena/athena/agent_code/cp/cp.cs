using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class CpOutput
    {
        [JsonPropertyName("source")]
        public string Source { get; set; } = string.Empty;

        [JsonPropertyName("destination")]
        public string Destination { get; set; } = string.Empty;

        [JsonPropertyName("copied")]
        public bool Copied { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CpOutput))]
    internal partial class CpJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "cp";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            CopyArgs? args;
            try
            {
                args = WireJson.Deserialize<CopyArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null || string.IsNullOrEmpty(args.source) || string.IsNullOrEmpty(args.destination))
            {
                _messageManager.WriteError(job.task.id, "Missing required parameters", "invalid_arguments");
                return Task.CompletedTask;
            }

            try
            {
                string source = PathHelper.ExpandPath(args.source);
                string destination = PathHelper.ExpandPath(args.destination);

                FileAttributes attr = File.GetAttributes(source);

                if (attr.HasFlag(FileAttributes.Directory))
                {
                    if (!CopyDirectory(source, destination, true))
                    {
                        _messageManager.WriteError(job.task.id, $"Failed to copy {source} to {destination}", "cp_error");
                        return Task.CompletedTask;
                    }
                }
                else
                {
                    if (Directory.Exists(destination))
                    {
                        destination = Path.Combine(destination, Path.GetFileName(source));
                    }

                    File.Copy(source, destination);
                }

                var output = new CpOutput
                {
                    Source = source,
                    Destination = destination,
                    Copied = true,
                };

                _messageManager.WriteJson(
                    job.task.id,
                    output,
                    CpJsonContext.Default.CpOutput,
                    MessageManagerExtensions.CreateEventMap("fw", $"{source} -> {destination}"));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "cp_error");
            }

            return Task.CompletedTask;
        }

        private static bool CopyDirectory(string sourceDir, string destinationDir, bool recursive)
        {
            var dir = new DirectoryInfo(sourceDir);
            if (!dir.Exists)
            {
                return false;
            }

            DirectoryInfo[] dirs = dir.GetDirectories();
            Directory.CreateDirectory(destinationDir);

            foreach (FileInfo file in dir.GetFiles())
            {
                string targetFilePath = Path.Combine(destinationDir, file.Name);
                file.CopyTo(targetFilePath);
            }

            if (recursive)
            {
                foreach (DirectoryInfo subDir in dirs)
                {
                    string newDestinationDir = Path.Combine(destinationDir, subDir.Name);
                    CopyDirectory(subDir.FullName, newDestinationDir, true);
                }
            }

            return true;
        }
    }
}
