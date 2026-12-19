using Agent.Interfaces;
using Agent.Managers;
using Agent.Models;
using Agent.Tests.TestClasses;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public class RportfwdTests
    {
        private static (TaskManager TaskManager, MessageManager MessageManager, IProxyPlugin Plugin) CreateRportfwdHarness()
        {
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("rportfwd");
            Assert.IsNotNull(loaded, "Failed to load rportfwd plugin");
            var proxyPlugin = (IProxyPlugin)loaded;

            var asm = new StubAssemblyManager();
            asm.Register("rportfwd", proxyPlugin);
            var tm = new TaskManager(logger, asm, mm, new TestTokenManager());
            return (tm, mm, proxyPlugin);
        }

        private static int GetFreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        private static ServerJob MakeRportfwdJob(string action, int lport, string? taskId = null)
        {
            return new ServerJob
            {
                task = new ServerTask
                {
                    id = taskId ?? Guid.NewGuid().ToString(),
                    command = "rportfwd",
                    parameters = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["action"] = action,
                        ["lport"] = lport
                    })
                }
            };
        }

        private static TaskResponse ReadSingleTaskResponse(MessageManager mm)
        {
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count, "Expected exactly one task response");
            var parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            return parsed;
        }

        private static async Task<List<ServerDatagram>> WaitForRpfwdDatagramsAsync(
            MessageManager mm,
            Func<List<ServerDatagram>, bool> condition,
            TimeSpan timeout)
        {
            var collected = new List<ServerDatagram>();
            DateTime deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                if (mm.HasResponses())
                {
                    string json = mm.GetAgentResponseString();
                    var gt = JsonSerializer.Deserialize<GetTasking>(json);
                    if (gt?.rpfwd is not null)
                    {
                        collected.AddRange(gt.rpfwd);
                    }

                    if (condition(collected))
                    {
                        return collected;
                    }
                }
                else
                {
                    TimeSpan remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    await mm.WaitForResponsesAsync(remaining, CancellationToken.None);
                }
            }

            return collected;
        }

        private static void AssertRportfwdStarted(TaskResponse response, int expectedPort)
        {
            Assert.AreNotEqual("error", response.status);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual("start", doc.RootElement.GetProperty("action").GetString());
            Assert.AreEqual(expectedPort, doc.RootElement.GetProperty("lport").GetInt32());
            Assert.IsTrue(doc.RootElement.GetProperty("started").GetBoolean());
        }

        [TestMethod]
        public async Task Rportfwd_InvalidPortAndAction_ReturnsError()
        {
            var (_, mm, plugin) = CreateRportfwdHarness();

            await plugin.Execute(MakeRportfwdJob("start", 0));
            TaskResponse resZero = ReadSingleTaskResponse(mm);
            Assert.AreEqual("error", resZero.status);
            using (JsonDocument err = JsonDocument.Parse(resZero.user_output))
            {
                Assert.AreEqual("invalid_port", err.RootElement.GetProperty("code").GetString());
            }

            await plugin.Execute(MakeRportfwdJob("start", 70000));
            TaskResponse resHigh = ReadSingleTaskResponse(mm);
            Assert.AreEqual("error", resHigh.status);
            using (JsonDocument err = JsonDocument.Parse(resHigh.user_output))
            {
                Assert.AreEqual("invalid_port", err.RootElement.GetProperty("code").GetString());
            }

            await plugin.Execute(MakeRportfwdJob("restart", 12345));
            TaskResponse resBadAction = ReadSingleTaskResponse(mm);
            Assert.AreEqual("error", resBadAction.status);
            using (JsonDocument err = JsonDocument.Parse(resBadAction.user_output))
            {
                Assert.AreEqual("invalid_action", err.RootElement.GetProperty("code").GetString());
            }
        }

        [TestMethod]
        public async Task Rportfwd_BindConflict_FailsSynchronouslyWithError()
        {
            TcpListener blocker = Socket.OSSupportsIPv6 ? TcpListener.Create(0) : new TcpListener(IPAddress.Any, 0);
            blocker.Start();
            int occupiedPort = ((IPEndPoint)blocker.LocalEndpoint).Port;

            try
            {
                var (_, mm, plugin) = CreateRportfwdHarness();
                await plugin.Execute(MakeRportfwdJob("start", occupiedPort));
                TaskResponse res = ReadSingleTaskResponse(mm);

                Assert.AreEqual("error", res.status, "Bind conflict must report error, not Listening.");
                using JsonDocument err = JsonDocument.Parse(res.user_output);
                Assert.AreEqual("bind_failed", err.RootElement.GetProperty("code").GetString());
                StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "Failed to bind");
            }
            finally
            {
                blocker.Stop();
            }
        }

        [TestMethod]
        public async Task Rportfwd_StartStopAndRestart_WorksAndCleansUpActiveClients()
        {
            int port = GetFreePort();
            var (_, mm, plugin) = CreateRportfwdHarness();

            try
            {
                // Start
                await plugin.Execute(MakeRportfwdJob("start", port));
                TaskResponse startRes = ReadSingleTaskResponse(mm);
                AssertRportfwdStarted(startRes, port);

                // Duplicate start fails
                await plugin.Execute(MakeRportfwdJob("start", port));
                TaskResponse dupRes = ReadSingleTaskResponse(mm);
                Assert.AreEqual("error", dupRes.status);
                using (JsonDocument dupErr = JsonDocument.Parse(dupRes.user_output))
                {
                    Assert.AreEqual("port_in_use", dupErr.RootElement.GetProperty("code").GetString());
                    Assert.AreEqual("Port in use.", dupErr.RootElement.GetProperty("error").GetString());
                }

                // Connect a local client
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);

                List<ServerDatagram> opened = await WaitForRpfwdDatagramsAsync(
                    mm,
                    list => list.Count > 0,
                    TimeSpan.FromSeconds(5));
                Assert.IsTrue(opened.Count >= 1);
                int connId = opened[0].server_id;

                // Stop must close listener AND emit exit for active child session
                await plugin.Execute(MakeRportfwdJob("stop", port));
                TaskResponse stopRes = ReadSingleTaskResponse(mm);
                Assert.AreNotEqual("error", stopRes.status);
                using (JsonDocument stopDoc = JsonDocument.Parse(stopRes.user_output))
                {
                    Assert.AreEqual("stop", stopDoc.RootElement.GetProperty("action").GetString());
                    Assert.AreEqual(port, stopDoc.RootElement.GetProperty("lport").GetInt32());
                    Assert.IsFalse(stopDoc.RootElement.GetProperty("started").GetBoolean());
                }

                List<ServerDatagram> closed = await WaitForRpfwdDatagramsAsync(
                    mm,
                    list => list.Any(d => d.server_id == connId && d.exit),
                    TimeSpan.FromSeconds(5));
                Assert.IsTrue(closed.Any(d => d.server_id == connId && d.exit));

                // Stop again reports error
                await plugin.Execute(MakeRportfwdJob("stop", port));
                TaskResponse stopAgainRes = ReadSingleTaskResponse(mm);
                Assert.AreEqual("error", stopAgainRes.status);
                using (JsonDocument stopAgainErr = JsonDocument.Parse(stopAgainRes.user_output))
                {
                    Assert.AreEqual("not_listening", stopAgainErr.RootElement.GetProperty("code").GetString());
                }

                // Port is free and can be restarted
                await plugin.Execute(MakeRportfwdJob("start", port));
                TaskResponse restartRes = ReadSingleTaskResponse(mm);
                AssertRportfwdStarted(restartRes, port);
            }
            finally
            {
                await plugin.Execute(MakeRportfwdJob("stop", port));
            }
        }

        [TestMethod]
        public async Task Rportfwd_ConcurrentClients_RouteIndependentlyWithoutCrossTalk()
        {
            int port = GetFreePort();
            var (tm, mm, plugin) = CreateRportfwdHarness();
            const int clientCount = 8;

            await plugin.Execute(MakeRportfwdJob("start", port));
            AssertRportfwdStarted(ReadSingleTaskResponse(mm), port);

            try
            {
                var clients = new List<TcpClient>();
                for (int i = 0; i < clientCount; i++)
                {
                    var tcp = new TcpClient();
                    await tcp.ConnectAsync(IPAddress.Loopback, port);
                    clients.Add(tcp);
                    byte[] msg = Encoding.UTF8.GetBytes($"CLIENT_{i:D2}_HELLO");
                    await tcp.GetStream().WriteAsync(msg);
                }

                // Collect inbound messages from all 8 clients via MessageManager
                var receivedByConn = new ConcurrentDictionary<int, MemoryStream>();
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < deadline)
                {
                    if (mm.HasResponses())
                    {
                        var gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                        if (gt?.rpfwd is not null)
                        {
                            foreach (var dg in gt.rpfwd)
                            {
                                var ms = receivedByConn.GetOrAdd(dg.server_id, _ => new MemoryStream());
                                if (!string.IsNullOrEmpty(dg.data))
                                {
                                    byte[] bytes = Convert.FromBase64String(dg.data);
                                    ms.Write(bytes, 0, bytes.Length);
                                }
                            }
                        }

                        if (receivedByConn.Count == clientCount
                            && receivedByConn.Values.All(ms => ms.Length >= "CLIENT_00_HELLO".Length))
                        {
                            break;
                        }
                    }
                    else
                    {
                        await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
                    }
                }

                Assert.AreEqual(clientCount, receivedByConn.Count, "Expected unique connection IDs for all clients");

                // Reply uniquely to each connection through TaskManager
                var replies = new List<ServerDatagram>();
                foreach (var kvp in receivedByConn)
                {
                    string greeting = Encoding.UTF8.GetString(kvp.Value.ToArray());
                    string replyText = $"ACK:{greeting}";
                    replies.Add(new ServerDatagram(kvp.Key, Convert.ToBase64String(Encoding.UTF8.GetBytes(replyText)), true));
                }

                await tm.HandleProxyResponses("rportfwd", replies);

                // Verify every client gets its exact matching ACK and EOF
                for (int i = 0; i < clientCount; i++)
                {
                    using TcpClient tcp = clients[i];
                    using var ms = new MemoryStream();
                    byte[] buf = new byte[256];
                    int read;
                    while ((read = await tcp.GetStream().ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5))) > 0)
                    {
                        ms.Write(buf, 0, read);
                    }

                    Assert.AreEqual($"ACK:CLIENT_{i:D2}_HELLO", Encoding.UTF8.GetString(ms.ToArray()));
                }
            }
            finally
            {
                await plugin.Execute(MakeRportfwdJob("stop", port));
            }
        }

        [TestMethod]
        public async Task Rportfwd_HalfClose_AllowsClientTrailingReplyAfterRemoteExit()
        {
            int port = GetFreePort();
            var (tm, mm, plugin) = CreateRportfwdHarness();
            await plugin.Execute(MakeRportfwdJob("start", port));
            AssertRportfwdStarted(ReadSingleTaskResponse(mm), port);

            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);

                List<ServerDatagram> opened = await WaitForRpfwdDatagramsAsync(
                    mm,
                    list => list.Count > 0,
                    TimeSpan.FromSeconds(5));
                int connId = opened[0].server_id;

                // Send data + exit (half-close) from Mythic side in one batch
                byte[] fromMythic = Encoding.UTF8.GetBytes("REQUEST_AND_FIN");
                await tm.HandleProxyResponses("rportfwd", new List<ServerDatagram>
                {
                    new ServerDatagram(connId, Convert.ToBase64String(fromMythic), true)
                });

                // Local client reads all bytes until FIN (0), then sends trailing bytes before closing
                using var incoming = new MemoryStream();
                byte[] buf = new byte[256];
                int n;
                while ((n = await client.GetStream().ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5))) > 0)
                {
                    incoming.Write(buf, 0, n);
                }

                CollectionAssert.AreEqual(fromMythic, incoming.ToArray());

                byte[] trailingReply = Encoding.UTF8.GetBytes("TRAILING_AFTER_FIN");
                await client.GetStream().WriteAsync(trailingReply);
                client.Client.Shutdown(SocketShutdown.Both);

                using var reassembled = new MemoryStream();
                bool sawExit = false;
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < deadline && !(sawExit && reassembled.Length >= trailingReply.Length))
                {
                    if (mm.HasResponses())
                    {
                        var gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                        if (gt?.rpfwd is not null)
                        {
                            foreach (var dg in gt.rpfwd.Where(d => d.server_id == connId))
                            {
                                if (!string.IsNullOrEmpty(dg.data))
                                {
                                    byte[] b = Convert.FromBase64String(dg.data);
                                    reassembled.Write(b, 0, b.Length);
                                }

                                sawExit |= dg.exit;
                            }
                        }
                    }
                    else
                    {
                        await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
                    }
                }

                Assert.IsTrue(sawExit);
                CollectionAssert.AreEqual(trailingReply, reassembled.ToArray());
            }
            finally
            {
                await plugin.Execute(MakeRportfwdJob("stop", port));
            }
        }

        [TestMethod]
        public async Task Rportfwd_MultiMegabyteTransfer_PreservesIntegrity()
        {
            int port = GetFreePort();
            var (_, mm, plugin) = CreateRportfwdHarness();
            await plugin.Execute(MakeRportfwdJob("start", port));
            AssertRportfwdStarted(ReadSingleTaskResponse(mm), port);

            try
            {
                const int totalBytes = 4 * 1024 * 1024; // 4 MiB
                byte[] original = new byte[totalBytes];
                Random.Shared.NextBytes(original);
                byte[] expectedHash = SHA256.HashData(original);

                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);

                List<ServerDatagram> opened = await WaitForRpfwdDatagramsAsync(
                    mm,
                    list => list.Count > 0,
                    TimeSpan.FromSeconds(5));
                int connId = opened[0].server_id;

                Task sendTask = Task.Run(async () =>
                {
                    await client.GetStream().WriteAsync(original);
                    client.Client.Shutdown(SocketShutdown.Send);
                });

                using var reassembled = new MemoryStream(totalBytes);
                bool sawExit = false;
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                while (DateTime.UtcNow < deadline && !(sawExit && reassembled.Length >= totalBytes))
                {
                    if (mm.HasResponses())
                    {
                        var gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                        if (gt?.rpfwd is not null)
                        {
                            foreach (var dg in gt.rpfwd.Where(d => d.server_id == connId))
                            {
                                if (!string.IsNullOrEmpty(dg.data))
                                {
                                    byte[] b = Convert.FromBase64String(dg.data);
                                    reassembled.Write(b, 0, b.Length);
                                }

                                sawExit |= dg.exit;
                            }
                        }
                    }
                    else
                    {
                        await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
                    }
                }

                await sendTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.IsTrue(sawExit);
                Assert.AreEqual(totalBytes, reassembled.Length);
                CollectionAssert.AreEqual(expectedHash, SHA256.HashData(reassembled.ToArray()));
            }
            finally
            {
                await plugin.Execute(MakeRportfwdJob("stop", port));
            }
        }
    }
}
