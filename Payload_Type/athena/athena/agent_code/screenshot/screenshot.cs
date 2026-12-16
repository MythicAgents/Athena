using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using screenshot;


namespace Agent
{
    public class Plugin : IPlugin
    {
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
                args = JsonSerializer.Deserialize<ScreenshotArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.Write($"Failed to parse arguments: {e.Message}", job.task.id, true, "error");
                return;
            }

            if (args is null)
            {
                messageManager.Write("Invalid screenshot parameters.", job.task.id, true, "error");
                return;
            }

            if (args.interval <= 0)
            {
                StopPeriodicCapture();
                await CaptureAndSendScreenshot(job.task.id);
            }
            else
            {
                StopPeriodicCapture();
                var localCts = new CancellationTokenSource();
                cts = localCts;
                int intervalSeconds = args.interval;
                _ = Task.Run(() => RunPeriodicCaptureAsync(job.task.id, intervalSeconds, localCts.Token));

                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = $"Capturing screenshots every {args.interval} seconds.",
                    task_id = job.task.id,
                });
            }
        }

        private void StopPeriodicCapture()
        {
            var previous = Interlocked.Exchange(ref cts, null);
            if (previous is not null)
            {
                try
                {
                    previous.Cancel();
                }
                finally
                {
                    previous.Dispose();
                }
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private async Task RunPeriodicCaptureAsync(string task_id, int intervalSeconds, CancellationToken token)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    await CaptureAndSendScreenshot(task_id);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                messageManager.Write($"Periodic screenshot error: {e.Message}", task_id, true, "error");
            }
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private Task CaptureAndSendScreenshot(string task_id)
        {
            List<Bitmap>? bitmaps = null;
            try
            {
                if (!ScreenCapture.TryCapture(out bitmaps, out string captureError))
                {
                    messageManager.Write($"Failed to capture screenshot: {captureError}", task_id, true, "error");
                    return Task.CompletedTask;
                }

                if (bitmaps.Count == 0)
                {
                    messageManager.Write("No monitors detected.", task_id, true, "error");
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
                    messageManager.Write("Invalid display dimensions.", task_id, true, "error");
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
                        messageManager.Write("Failed to convert screenshot to bytes.", task_id, true, "error");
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
                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = "Screenshot captured.",
                    task_id = task_id,
                    process_response = new Dictionary<string, string> { { "message", combinedBitmapBase64 } },
                });
            }
            catch (Exception e)
            {
                messageManager.Write($"Failed to capture screenshot: {e}", task_id, true, "error");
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
