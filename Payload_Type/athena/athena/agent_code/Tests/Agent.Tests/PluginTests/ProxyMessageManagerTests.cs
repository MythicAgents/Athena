using Agent.Interfaces;
using Agent.Managers;
using Agent.Models;
using Agent.Tests.TestClasses;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    internal sealed class StubAssemblyManager : IAssemblyManager
    {
        private readonly Dictionary<string, IPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);

        public void Register(string name, IPlugin plugin) => _plugins[name] = plugin;

        public bool LoadAssembly(byte[] buf, out string? error, out string? errorCode)
        {
            error = null;
            errorCode = null;
            return false;
        }

        public bool LoadPlugin(string pluginName, byte[] buf, out string? error)
        {
            error = null;
            return false;
        }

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

        public bool TryGetPlugin<T>(string name, [NotNullWhen(true)] out T? plugin) where T : IPlugin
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

        [TestMethod]
        public void DrainDatagrams_HeavyProducerDoesNotStarveOtherConnections()
        {
            // Arrange
            using var mm = new MessageManager
            {
                MaxDrainBytes = 1024
            };

            byte[] conn1Initial = Enumerable.Repeat((byte)0x11, 2048).ToArray();
            byte[] conn1Refill = Enumerable.Repeat((byte)0x12, 1024).ToArray();
            byte[] conn2Payload = Enumerable.Repeat((byte)0x22, 2048).ToArray();
            byte[] conn3Payload = Enumerable.Repeat((byte)0x33, 2048).ToArray();

            mm.AddDatagram(DatagramSource.Socks5, 1, conn1Initial, exit: false);
            mm.AddDatagram(DatagramSource.Socks5, 2, conn2Payload, exit: false);
            mm.AddDatagram(DatagramSource.Socks5, 3, conn3Payload, exit: false);

            // Act: drain 3 cycles while connection 1 keeps refilling after its turn
            var servedIds = new List<int>();
            var receivedByConn = new Dictionary<int, MemoryStream>
            {
                [1] = new MemoryStream(),
                [2] = new MemoryStream(),
                [3] = new MemoryStream(),
            };

            for (int cycle = 0; cycle < 3; cycle++)
            {
                GetTasking? gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                Assert.IsNotNull(gt?.socks);
                Assert.AreEqual(1, gt.socks.Count);

                ServerDatagram dg = gt.socks[0];
                servedIds.Add(dg.server_id);
                byte[] bytes = Convert.FromBase64String(dg.data);
                receivedByConn[dg.server_id].Write(bytes, 0, bytes.Length);

                if (cycle == 0)
                {
                    // Refill connection 1 after its partial drain to exercise offset compaction too
                    mm.AddDatagram(DatagramSource.Socks5, 1, conn1Refill, exit: true);
                }
            }

            // Assert strict round-robin: 1, then 2, then 3 (no starvation)
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, servedIds);

            // Drain remaining data and verify full byte-for-byte integrity for connection 1
            while (mm.HasResponses())
            {
                GetTasking? gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                if (gt?.socks is null)
                {
                    continue;
                }

                foreach (ServerDatagram dg in gt.socks)
                {
                    byte[] bytes = Convert.FromBase64String(dg.data);
                    receivedByConn[dg.server_id].Write(bytes, 0, bytes.Length);
                }
            }

            byte[] expectedConn1 = conn1Initial.Concat(conn1Refill).ToArray();
            CollectionAssert.AreEqual(expectedConn1, receivedByConn[1].ToArray());
            CollectionAssert.AreEqual(conn2Payload, receivedByConn[2].ToArray());
            CollectionAssert.AreEqual(conn3Payload, receivedByConn[3].ToArray());
        }

        [TestMethod]
        public void ProxyLimits_RejectNonPositiveValues()
        {
            using var mm = new MessageManager();

            Assert.ThrowsException<ArgumentOutOfRangeException>(() => mm.MaxDrainBytes = 0);
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => mm.MaxDrainBytes = -1);
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => mm.MaxBufferedBytesPerConnection = 0);
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => mm.MaxTotalBufferedBytes = 0);
        }

        [TestMethod]
        public async Task AddDatagram_EmptyNonExitPreservedForOpenAnnouncement_AndDisposeReleasesBackpressure()
        {
            using var mm = new MessageManager
            {
                MaxBufferedBytesPerConnection = 1024,
                MaxDrainBytes = 1024,
            };

            // Rportfwd relies on empty non-exit datagrams to announce newly accepted connections.
            mm.AddDatagram(DatagramSource.RPortFwd, 5, ReadOnlySpan<byte>.Empty, exit: false);
            Assert.IsTrue(mm.HasResponses());
            GetTasking? opened = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
            Assert.IsNotNull(opened?.rpfwd);
            Assert.AreEqual(1, opened.rpfwd.Count);
            Assert.AreEqual(5, opened.rpfwd[0].server_id);
            Assert.AreEqual(string.Empty, opened.rpfwd[0].data);
            Assert.IsFalse(opened.rpfwd[0].exit);

            mm.AddDatagram(DatagramSource.Socks5, 5, new byte[1024], exit: false);
            Task backpressureWait = mm.WaitForBackpressureAsync(DatagramSource.Socks5, 5, CancellationToken.None).AsTask();
            Assert.IsFalse(backpressureWait.IsCompleted);

            mm.Dispose();

            await backpressureWait.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsFalse(mm.HasResponses());
        }
    }
}
