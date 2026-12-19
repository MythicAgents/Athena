using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class PortBenderPluginTests
    {
        private static ServerJob MakeJob(object parameters, string taskId = "pb-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "port-bender",
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private static int GetFreeLoopbackPort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        [TestMethod]
        public async Task PortBenderPlugin_InvalidParameters_ReturnErrorResponses()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("port-bender");
            Assert.IsNotNull(plugin, "Failed to load port-bender plugin.");

            // Malformed JSON
            using var badJson = new ServerJob(new ServerTask { id = "pb-bad", command = "port-bender", parameters = "{bad" });
            await plugin.Execute(badJson);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);
            StringAssert.Contains(badResp.user_output, "Failed to parse parameters");

            // Missing destination
            using var missingDest = MakeJob(new Dictionary<string, object> { ["port"] = 12345 }, "pb-nodest");
            await plugin.Execute(missingDest);
            TaskResponse? noDestResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(noDestResp);
            Assert.AreEqual("error", noDestResp.status);
            StringAssert.Contains(noDestResp.user_output, "Destination is required");

            // Malformed destination port
            using var badDest = MakeJob(new Dictionary<string, object> { ["port"] = 12345, ["destination"] = "127.0.0.1:99999" }, "pb-baddest");
            await plugin.Execute(badDest);
            TaskResponse? badDestResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badDestResp);
            Assert.AreEqual("error", badDestResp.status);
            StringAssert.Contains(badDestResp.user_output, "Failed to parse destination");

            // Invalid local port
            using var badPort = MakeJob(new Dictionary<string, object> { ["port"] = 0, ["destination"] = "127.0.0.1:8080" }, "pb-badport");
            await plugin.Execute(badPort);
            TaskResponse? badPortResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badPortResp);
            Assert.AreEqual("error", badPortResp.status);
            StringAssert.Contains(badPortResp.user_output, "Failed to parse local port");
        }

        [TestMethod]
        public async Task PortBenderPlugin_ForwardsTrafficToLoopbackEchoServerAndStopsCleanly()
        {
            // Arrange — real loopback echo server acting as the remote destination
            using var echoCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var echoServer = new TcpListener(IPAddress.Loopback, 0);
            echoServer.Start();
            int remotePort = ((IPEndPoint)echoServer.LocalEndpoint).Port;

            Task echoLoop = Task.Run(async () =>
            {
                try
                {
                    using TcpClient accepted = await echoServer.AcceptTcpClientAsync(echoCts.Token);
                    using NetworkStream stream = accepted.GetStream();
                    byte[] buffer = new byte[1024];
                    int read = await stream.ReadAsync(buffer, echoCts.Token);
                    if (read > 0)
                    {
                        await stream.WriteAsync(buffer.AsMemory(0, read), echoCts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (SocketException)
                {
                }
            }, echoCts.Token);

            int localPort = GetFreeLoopbackPort();
            var mm = new TestMessageManager();
            Assembly pbAsm = Assembly.Load("port-bender, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            Type pbType = pbAsm.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            var plugin = (IPlugin)Activator.CreateInstance(
                pbType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, IPAddress.Loopback },
                culture: null)!;

            try
            {
                // Act — start forwarding localPort -> 127.0.0.1:remotePort
                using var startJob = MakeJob(new Dictionary<string, object>
                {
                    ["port"] = localPort,
                    ["destination"] = $"127.0.0.1:{remotePort}",
                }, "pb-start");
                await plugin.Execute(startJob);

                TaskResponse? startResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(startResp);
                Assert.AreEqual("Started Listener.", startResp.user_output);

                // Retry connect briefly while background Task.Run binds the listening socket
                using var client = new TcpClient();
                Exception? lastConnectError = null;
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    try
                    {
                        await client.ConnectAsync(IPAddress.Loopback, localPort, echoCts.Token);
                        lastConnectError = null;
                        break;
                    }
                    catch (SocketException ex)
                    {
                        lastConnectError = ex;
                        await Task.Delay(50, echoCts.Token);
                    }
                }

                Assert.IsNull(lastConnectError, $"Could not connect to port-bender listener on port {localPort}: {lastConnectError?.Message}");

                byte[] payload = Encoding.UTF8.GetBytes("athena-port-bender-roundtrip");
                using NetworkStream clientStream = client.GetStream();
                await clientStream.WriteAsync(payload, echoCts.Token);

                byte[] responseBuffer = new byte[payload.Length];
                int totalRead = 0;
                while (totalRead < payload.Length)
                {
                    int n = await clientStream.ReadAsync(responseBuffer.AsMemory(totalRead), echoCts.Token);
                    Assert.IsTrue(n > 0, "Remote socket closed before echoing full payload.");
                    totalRead += n;
                }

                // Assert echoed data matches
                Assert.AreEqual("athena-port-bender-roundtrip", Encoding.UTF8.GetString(responseBuffer));

                // Stop listener cleanly (second invocation stops active forwarder with zero errors)
                int countBeforeStop = mm.taskResponses.Count;
                using var stopJob = MakeJob(new Dictionary<string, object>(), "pb-stop");
                await plugin.Execute(stopJob);

                List<TaskResponse> stopResponses = mm.taskResponses
                    .Skip(countBeforeStop)
                    .Select(json => JsonSerializer.Deserialize<TaskResponse>(json)!)
                    .ToList();

                Assert.IsFalse(stopResponses.Any(r => r.status == "error"), "Stopping port-bender should not emit socket errors.");
                Assert.IsTrue(stopResponses.Any(r => r.task_id == "pb-start" && r.user_output == "Listener Stopped."));
                Assert.IsTrue(stopResponses.Any(r => r.task_id == "pb-stop" && r.user_output == "Listener Stopped."));
            }
            finally
            {
                echoCts.Cancel();
                echoServer.Stop();
                await echoLoop;
            }
        }
    }
}
