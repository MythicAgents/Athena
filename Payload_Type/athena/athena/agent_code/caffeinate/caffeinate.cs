using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class CaffeinateEvent
    {
        [JsonPropertyName("active")]
        public bool Active { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CaffeinateEvent))]
    internal partial class CaffeinateJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "caffeinate";
        private IMessageManager messageManager { get; set; }
        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, int dwFlags, int dwExtraInfo);
        private const int VK_F15 = 0x7E;
        private const int KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const int KEYEVENTF_KEYUP = 0x0002;
        private readonly object _stateLock = new();
        private bool running = false;
        private CancellationTokenSource? cts;

        private static void PressKey(byte keyCode)
        {
            keybd_event(keyCode, 0, KEYEVENTF_EXTENDEDKEY, 0);
        }

        private static void ReleaseKey(byte keyCode)
        {
            keybd_event(keyCode, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, 0);
        }


        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public async Task Execute(ServerJob job)
        {
            CancellationTokenSource? localCts = null;
            bool stopping = false;

            lock (_stateLock)
            {
                if (running)
                {
                    cts?.Cancel();
                    running = false;
                    stopping = true;
                }
                else
                {
                    localCts = CancellationTokenSource.CreateLinkedTokenSource(job.cancellationtokensource.Token);
                    cts = localCts;
                    running = true;
                }
            }

            if (stopping)
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new CaffeinateEvent { Active = false },
                    CaffeinateJsonContext.Default.CaffeinateEvent,
                    completed: true);
                return;
            }

            try
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new CaffeinateEvent { Active = true },
                    CaffeinateJsonContext.Default.CaffeinateEvent,
                    completed: false);

                CancellationToken token = localCts!.Token;
                while (!token.IsCancellationRequested)
                {
                    ReleaseKey(VK_F15);
                    try
                    {
                        await Task.Delay(59000, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                messageManager.WriteNdJson(
                    job.task.id,
                    new CaffeinateEvent { Active = false },
                    CaffeinateJsonContext.Default.CaffeinateEvent,
                    completed: true);
            }
            catch (Exception e)
            {
                messageManager.WriteNdJson(
                    job.task.id,
                    new ErrorOutput { Error = e.ToString(), Code = "caffeinate_error" },
                    StructuredOutputJsonContext.Default.ErrorOutput,
                    completed: true,
                    status: "error");
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(cts, localCts))
                    {
                        running = false;
                        cts = null;
                    }
                    localCts?.Dispose();
                }
            }
        }
    }
}
