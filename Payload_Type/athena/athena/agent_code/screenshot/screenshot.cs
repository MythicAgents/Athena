using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using screenshot;

namespace Agent
{
    internal sealed class ScreenshotOutput
    {
        [JsonPropertyName("captured")]
        public bool Captured { get; set; }

        [JsonPropertyName("monitors")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Monitors { get; set; }

        [JsonPropertyName("width")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Width { get; set; }

        [JsonPropertyName("height")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Height { get; set; }

        [JsonPropertyName("bytes")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Bytes { get; set; }

        [JsonPropertyName("interval_seconds")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int IntervalSeconds { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(ScreenshotOutput))]
    internal partial class ScreenshotJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private const int MaxIntervalSeconds = 4294967;
        public string Name => "screenshot";
        private IMessageManager messageManager { get; set; }
        private CancellationTokenSource? cts;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        public async Task Execute(ServerJob job)
        {
            ScreenshotArgs? args;
            try
            {
                args = WireJson.Deserialize<ScreenshotArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "Invalid screenshot parameters.", "invalid_arguments");
                return;
            }

            if (args.interval <= 0)
            {
                CancelAndReplaceCts(null);
                await CaptureAndSendScreenshot(job.task.id, periodic: false);
            }
            else
            {
                if (args.interval > MaxIntervalSeconds)
                {
                    messageManager.WriteError(
                        job.task.id,
                        $"Invalid screenshot interval: must be at most {MaxIntervalSeconds} seconds.",
                        "invalid_interval");
                    return;
                }

                var localCts = CancellationTokenSource.CreateLinkedTokenSource(job.cancellationtokensource.Token);
                CancelAndReplaceCts(localCts);
                int intervalSeconds = args.interval;

                messageManager.WriteNdJson(
                    job.task.id,
                    new ScreenshotOutput
                    {
                        Captured = false,
                        IntervalSeconds = args.interval,
                    },
                    ScreenshotJsonContext.Default.ScreenshotOutput,
                    completed: false);

                _ = Task.Run(() => RunPeriodicCaptureAsync(job.task.id, intervalSeconds, localCts));
            }
        }

        private void CancelAndReplaceCts(CancellationTokenSource? replacement)
        {
            var previous = Interlocked.Exchange(ref cts, replacement);
            if (previous is not null)
            {
                try
                {
                    previous.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private async Task RunPeriodicCaptureAsync(string task_id, int intervalSeconds, CancellationTokenSource localCts)
        {
            using (localCts)
            {
                try
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
                    while (await timer.WaitForNextTickAsync(localCts.Token))
                    {
                        await CaptureAndSendScreenshot(task_id, periodic: true);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception e)
                {
                    messageManager.WriteNdJson(
                        task_id,
                        new ErrorOutput { Error = $"Periodic screenshot error: {e.Message}", Code = "screenshot_error" },
                        StructuredOutputJsonContext.Default.ErrorOutput,
                        completed: true,
                        status: "error");
                    return;
                }
                finally
                {
                    Interlocked.CompareExchange(ref cts, null, localCts);
                }

                messageManager.WriteComplete(task_id);
            }
        }

        private void EmitCaptureError(string task_id, string error, string code, bool periodic)
        {
            if (periodic)
            {
                messageManager.WriteNdJson(
                    task_id,
                    new ErrorOutput { Error = error, Code = code },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: false,
                    status: "error");
            }
            else
            {
                messageManager.WriteError(task_id, error, code);
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private Task CaptureAndSendScreenshot(string task_id, bool periodic = false)
        {
            List<Bitmap>? bitmaps = null;
            try
            {
                if (!ScreenCapture.TryCapture(out bitmaps, out string captureError))
                {
                    EmitCaptureError(task_id, $"Failed to capture screenshot: {captureError}", "capture_failed", periodic);
                    return Task.CompletedTask;
                }

                if (bitmaps.Count == 0)
                {
                    EmitCaptureError(task_id, "No monitors detected.", "no_monitors", periodic);
                    return Task.CompletedTask;
                }

                int combinedWidth = 0;
                int maxHeight = 0;
                foreach (var bitmap in bitmaps)
                {
                    combinedWidth += bitmap.Width;
                    if (bitmap.Height > maxHeight)
                    {
                        maxHeight = bitmap.Height;
                    }
                }

                if (combinedWidth <= 0 || maxHeight <= 0)
                {
                    EmitCaptureError(task_id, "Invalid display dimensions.", "invalid_dimensions", periodic);
                    return Task.CompletedTask;
                }

                byte[] outputBytes;
                using (var combinedBitmap = new Bitmap(combinedWidth, maxHeight))
                {
                    using (var graphics = Graphics.FromImage(combinedBitmap))
                    {
                        int x = 0;
                        foreach (var bitmap in bitmaps)
                        {
                            graphics.DrawImage(bitmap, x, 0);
                            x += bitmap.Width;
                        }
                    }

                    var converter = new ImageConverter();
                    var combinedBitmapBytes = converter.ConvertTo(combinedBitmap, typeof(byte[])) as byte[];
                    if (combinedBitmapBytes is null)
                    {
                        EmitCaptureError(task_id, "Failed to convert screenshot to bytes.", "conversion_failed", periodic);
                        return Task.CompletedTask;
                    }

                    using (var memoryStream = new MemoryStream())
                    {
                        using (var gzipStream = new GZipStream(memoryStream, CompressionMode.Compress))
                        {
                            gzipStream.Write(combinedBitmapBytes, 0, combinedBitmapBytes.Length);
                        }
                        outputBytes = memoryStream.ToArray();
                    }
                }

                var combinedBitmapBase64 = Convert.ToBase64String(outputBytes);
                string metadataJson = JsonSerializer.Serialize(
                    new ScreenshotOutput
                    {
                        Captured = true,
                        Monitors = bitmaps.Count,
                        Width = combinedWidth,
                        Height = maxHeight,
                        Bytes = outputBytes.Length,
                    },
                    ScreenshotJsonContext.Default.ScreenshotOutput);

                var resp = new TaskResponse
                {
                    completed = !periodic,
                    user_output = periodic ? metadataJson + "\n" : metadataJson,
                    task_id = task_id,
                    process_response = new Dictionary<string, string> { { "message", combinedBitmapBase64 } },
                };

                messageManager.AddTaskResponse(resp.ToJson());
                if (!periodic)
                {
                    messageManager.CompleteJob(task_id);
                }
            }
            catch (Exception e)
            {
                EmitCaptureError(task_id, $"Failed to capture screenshot: {e}", "screenshot_error", periodic);
            }
            finally
            {
                if (bitmaps is not null)
                {
                    foreach (var bitmap in bitmaps)
                    {
                        bitmap.Dispose();
                    }
                }
            }

            return Task.CompletedTask;
        }
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal class ScreenCapture
    {
        internal static bool TryCapture(out List<Bitmap> bitmaps, out string error)
        {
            bitmaps = new List<Bitmap>();
            error = string.Empty;

            if (!TryGetDisplayInfos(out var displays, out error))
            {
                return false;
            }

            try
            {
                foreach (var displayInfo in displays)
                {
                    var bounds = displayInfo.Bounds;
                    if (bounds.Width <= 0 || bounds.Height <= 0)
                    {
                        continue;
                    }

                    var bitmap = new Bitmap(bounds.Width, bounds.Height);
                    using (var graphics = Graphics.FromImage(bitmap))
                    {
                        graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bitmap.Size);
                    }
                    bitmaps.Add(bitmap);
                }

                return true;
            }
            catch (Exception e)
            {
                foreach (var bmp in bitmaps)
                {
                    bmp.Dispose();
                }
                bitmaps.Clear();
                error = e.Message;
                return false;
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        private class DisplayInfo
        {
            public Rectangle Bounds { get; set; }
        }

        private static bool TryGetDisplayInfos(out List<DisplayInfo> monitors, out string error)
        {
            monitors = new List<DisplayInfo>();
            error = string.Empty;

            var list = monitors;
            var proc = new MonitorEnumProc((IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData) =>
            {
                list.Add(new DisplayInfo
                {
                    Bounds = new Rectangle(lprcMonitor.left, lprcMonitor.top, lprcMonitor.right - lprcMonitor.left, lprcMonitor.bottom - lprcMonitor.top)
                });
                return true;
            });

            if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero))
            {
                error = $"EnumDisplayMonitors failed with Win32 error {Marshal.GetLastWin32Error()}.";
                return false;
            }

            return true;
        }
    }
}
