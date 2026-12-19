using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class DriveOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("format")]
        public string Format { get; set; } = string.Empty;

        [JsonPropertyName("free_bytes")]
        public long FreeBytes { get; set; }

        [JsonPropertyName("total_bytes")]
        public long TotalBytes { get; set; }

        [JsonPropertyName("is_ready")]
        public bool IsReady { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<DriveOutput>))]
    internal partial class DrivesJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "drives";
        private readonly IMessageManager _messageManager;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            _messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            try
            {
                DriveInfo[] drives = DriveInfo.GetDrives();
                var output = new List<DriveOutput>(drives.Length);

                foreach (DriveInfo drive in drives)
                {
                    output.Add(MapDrive(drive));
                }

                _messageManager.WriteJson(job.task.id, output, DrivesJsonContext.Default.ListDriveOutput);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, e.Message, "drives_error");
            }

            return Task.CompletedTask;
        }

        private static DriveOutput MapDrive(DriveInfo drive)
        {
            bool isReady = drive.IsReady;
            var item = new DriveOutput
            {
                Name = drive.Name,
                Type = drive.DriveType.ToString(),
                IsReady = isReady,
            };

            if (!isReady)
            {
                return item;
            }

            try
            {
                item.Label = drive.VolumeLabel ?? string.Empty;
                item.Format = drive.DriveFormat ?? string.Empty;
                item.FreeBytes = drive.TotalFreeSpace;
                item.TotalBytes = drive.TotalSize;
            }
            catch
            {
                item.IsReady = false;
            }

            return item;
        }
    }
}
