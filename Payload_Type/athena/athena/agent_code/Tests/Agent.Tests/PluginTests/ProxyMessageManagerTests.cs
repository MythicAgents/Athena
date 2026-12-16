using Agent.Interfaces;
using Agent.Managers;
using Agent.Models;
using Agent.Tests.TestClasses;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    internal sealed class StubAssemblyManager : IAssemblyManager
    {
        private readonly Dictionary<string, IPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);

        public void Register(string name, IPlugin plugin) => _plugins[name] = plugin;

        public bool LoadAssemblyAsync(string task_id, byte[] buf) => false;
        public bool LoadPluginAsync(string task_id, string pluginName, byte[] buf) => false;

        public bool TryGetPlugin(string name, out IPlugin? plugin) => _plugins.TryGetValue(name, out plugin);

        public bool TryGetPlugin(string name, out IFilePlugin? plugin)
        {
            plugin = _plugins.TryGetValue(name, out var p) ? p as IFilePlugin : null;
            return plugin is not null;
        }

        public bool TryGetPlugin(string name, out IProxyPlugin? plugin)
        {
            plugin = _plugins.TryGetValue(name, out var p) ? p as IProxyPlugin : null;
            return plugin is not null;
        }

        public bool TryGetPlugin(string name, out IForwarderPlugin? plugin)
        {
            plugin = _plugins.TryGetValue(name, out var p) ? p as IForwarderPlugin : null;
            return plugin is not null;
        }

        public bool TryGetPlugin<T>(string name, out T? plugin) where T : IPlugin
        {
            if (_plugins.TryGetValue(name, out var p) && p is T typed)
            {
                plugin = typed;
                return true;
            }

            plugin = default;
            return false;
        }
    }

    internal sealed class RecordingProxyPlugin : IProxyPlugin
    {
        public string Name => "recording";
        public ConcurrentQueue<string> RecordedOrder { get; } = new();
        private int _inFlight;
        public int MaxConcurrency { get; private set; }

        public Task Execute(ServerJob job) => Task.CompletedTask;

        public async Task HandleDatagram(ServerDatagram sm)
        {
            int current = Interlocked.Increment(ref _inFlight);
            if (current > MaxConcurrency)
            {
                MaxConcurrency = current;
            }

            // Introduce jitter on earlier items to prove sequential execution even under async delays.
            if (sm.data == "first")
            {
                await Task.Delay(30);
            }

            RecordedOrder.Enqueue($"{sm.server_id}:{sm.data}:{sm.exit}");
            Interlocked.Decrement(ref _inFlight);
        }
    }

    [TestClass]
    public class ProxyMessageManagerTests
    {
        [TestMethod]
        public void ServerDatagram_Constructor_DoesNotEagerlyBase64Encode()
        {
            byte[] payload = Encoding.UTF8.GetBytes("hello world");
            var dg = new ServerDatagram(42, payload, false);

            Assert.AreEqual(string.Empty, dg.data);
            CollectionAssert.AreEqual(payload, dg.bdata);
        }

        [TestMethod]
        public void GetAgentResponseString_OmitsEmptyProxyArrays()
        {
            var mm = new MessageManager(new TestLogger());

            string json = mm.GetAgentResponseString();
            using JsonDocument doc = JsonDocument.Parse(json);

            Assert.IsFalse(doc.RootElement.TryGetProperty("socks", out _));
            Assert.IsFalse(doc.RootElement.TryGetProperty("rpfwd", out _));
            Assert.IsFalse(doc.RootElement.TryGetProperty("delegates", out _));
            Assert.IsFalse(doc.RootElement.TryGetProperty("interactive", out _));
        }

        [TestMethod]
        public void DrainDatagrams_RespectsBudgetAndDefersExitUntilTail()
        {
            var mm = new MessageManager(new TestLogger())
            {
                MaxDrainBytes = 1024
            };

            byte[] payload = new byte[2500];
            Random.Shared.NextBytes(payload);
            mm.AddDatagram(DatagramSource.Socks5, 7, payload, exit: true);

            using var reassembled = new MemoryStream();
            int drainCount = 0;
            bool sawExit = false;

            while (mm.HasResponses())
            {
                string json = mm.GetAgentResponseString();
                var gt = JsonSerializer.Deserialize<GetTasking>(json);
                Assert.IsNotNull(gt?.socks);
                Assert.AreEqual(1, gt.socks.Count);
                ServerDatagram dg = gt.socks[0];
                byte[] chunk = Convert.FromBase64String(dg.data);
                Assert.IsTrue(chunk.Length <= 1024);
                reassembled.Write(chunk, 0, chunk.Length);
                drainCount++;

                if (mm.HasResponses())
                {
                    Assert.IsFalse(dg.exit, "exit flag must not be emitted before final tail bytes");
                }
                else
                {
                    sawExit = dg.exit;
                }
            }

            Assert.AreEqual(3, drainCount);
            Assert.IsTrue(sawExit);
            CollectionAssert.AreEqual(payload, reassembled.ToArray());
        }

        [TestMethod]
        public async Task BackpressureGate_BlocksAtHighWaterMarkAndUnblocksOnDrain()
        {
            var mm = new MessageManager(new TestLogger())
            {
                MaxBufferedBytesPerConnection = 4096,
                MaxDrainBytes = 4096
            };

            byte[] chunk = new byte[4096];
            mm.AddDatagram(DatagramSource.Socks5, 1, chunk, exit: false);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task waitTask = mm.WaitForBackpressureAsync(DatagramSource.Socks5, 1, cts.Token).AsTask();

            await Task.Delay(50);
            Assert.IsFalse(waitTask.IsCompleted, "Backpressure gate should block when buffer >= high-water mark");

            _ = mm.GetAgentResponseString();
            await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(waitTask.IsCompletedSuccessfully);
        }

        [TestMethod]
        public async Task WakeupSignals_CompleteImmediatelyOnNewData()
        {
            var mm = new MessageManager(new TestLogger());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            var sw = Stopwatch.StartNew();
            Task waitResponse = mm.WaitForResponsesAsync(TimeSpan.FromSeconds(10), cts.Token);
            Task waitProxy = mm.WaitForProxyDataAsync(TimeSpan.FromSeconds(10), cts.Token);

            await Task.Delay(30);
            mm.AddDatagram(DatagramSource.RPortFwd, 99, Encoding.ASCII.GetBytes("hi"), exit: false);

            await Task.WhenAll(waitResponse, waitProxy).WaitAsync(TimeSpan.FromSeconds(2));
            sw.Stop();

            Assert.IsTrue(sw.ElapsedMilliseconds < 1500, $"Expected fast wakeup, took {sw.ElapsedMilliseconds}ms");
            Assert.IsTrue(mm.HasActiveProxyTraffic());
        }

        [TestMethod]
        public async Task TaskManager_HandleProxyResponses_DispatchesSequentiallyAcrossConcurrentBatches()
        {
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            var asm = new StubAssemblyManager();
            var recorder = new RecordingProxyPlugin();
            asm.Register("socks", recorder);
            var tm = new TaskManager(logger, asm, mm, new TestTokenManager());

            var batch1 = new List<ServerDatagram>
            {
                new ServerDatagram(1, "first", false),
                new ServerDatagram(1, "second", false)
            };
            var batch2 = new List<ServerDatagram>
            {
                new ServerDatagram(1, "third", true)
            };

            Task t1 = tm.HandleProxyResponses("socks", batch1);
            Task t2 = tm.HandleProxyResponses("socks", batch2);
            await Task.WhenAll(t1, t2);

            Assert.AreEqual(1, recorder.MaxConcurrency, "Proxy datagrams must never execute concurrently");
            CollectionAssert.AreEqual(
                new[] { "1:first:False", "1:second:False", "1:third:True" },
                recorder.RecordedOrder.ToArray());
        }
    }
}
