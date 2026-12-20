using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class PortfwdPluginTests
    {
        private static ServerJob MakeJob(object parameters, string taskId = "pf-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "portfwd",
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
        public async Task PortfwdPlugin_ForwardsTrafficToLoopbackEchoServerAndStopsCleanly()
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
            Assembly pfAsm = Assembly.Load("portfwd, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            Type pfType = pfAsm.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            var plugin = (IPlugin)Activator.CreateInstance(
                pfType,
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
                }, "pf-start");
                await plugin.Execute(startJob);

                TaskResponse? startResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(startResp);
                Assert.IsFalse(startResp.completed);
                using (JsonDocument startDoc = JsonDocument.Parse(startResp.user_output.Trim()))
                {
                    Assert.AreEqual("start", startDoc.RootElement.GetProperty("action").GetString());
                    Assert.IsTrue(startDoc.RootElement.GetProperty("running").GetBoolean());
                    Assert.AreEqual(localPort, startDoc.RootElement.GetProperty("port").GetInt32());
                    Assert.AreEqual($"127.0.0.1:{remotePort}", startDoc.RootElement.GetProperty("destination").GetString());
                    Assert.AreEqual("127.0.0.1", startDoc.RootElement.GetProperty("resolved_ip").GetString());
                }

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

                Assert.IsNull(lastConnectError, $"Could not connect to portfwd listener on port {localPort}: {lastConnectError?.Message}");

                byte[] payload = Encoding.UTF8.GetBytes("athena-portfwd-roundtrip");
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
                Assert.AreEqual("athena-portfwd-roundtrip", Encoding.UTF8.GetString(responseBuffer));

                // Stop listener cleanly (second invocation stops active forwarder with zero errors)
                int countBeforeStop = mm.taskResponses.Count;
                using var stopJob = MakeJob(new Dictionary<string, object>(), "pf-stop");
                await plugin.Execute(stopJob);

                List<TaskResponse> stopResponses = mm.taskResponses
                    .Skip(countBeforeStop)
                    .Select(json => JsonSerializer.Deserialize<TaskResponse>(json)!)
                    .ToList();

                Assert.IsFalse(stopResponses.Any(r => r.status == "error"), "Stopping portfwd should not emit socket errors.");
                TaskResponse startTaskStop = stopResponses.Single(r => r.task_id == "pf-start");
                TaskResponse stopTaskStop = stopResponses.Single(r => r.task_id == "pf-stop");
                Assert.IsTrue(startTaskStop.completed);
                Assert.IsTrue(stopTaskStop.completed);
                foreach (TaskResponse stopResp in new[] { startTaskStop, stopTaskStop })
                {
                    using JsonDocument stopDoc = JsonDocument.Parse(stopResp.user_output.Trim());
                    Assert.AreEqual("stop", stopDoc.RootElement.GetProperty("action").GetString());
                    Assert.IsFalse(stopDoc.RootElement.GetProperty("running").GetBoolean());
                    Assert.AreEqual(localPort, stopDoc.RootElement.GetProperty("port").GetInt32());
                }

                // Explicit action="stop" when not running returns not_running error
                using var stopWhenIdleJob = MakeJob(new Dictionary<string, object> { ["action"] = "stop" }, "pf-stop-idle");
                await plugin.Execute(stopWhenIdleJob);
                TaskResponse? idleErrResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(idleErrResp);
                Assert.AreEqual("error", idleErrResp.status);
                using (JsonDocument idleErrDoc = JsonDocument.Parse(idleErrResp.user_output.Trim()))
                {
                    Assert.AreEqual("not_running", idleErrDoc.RootElement.GetProperty("code").GetString());
                }

                // Explicit action="start", duplicate action="start" returns already_running, explicit action="stop" stops cleanly
                int secondPort = GetFreeLoopbackPort();
                using var explicitStartJob = MakeJob(new Dictionary<string, object>
                {
                    ["action"] = "start",
                    ["port"] = secondPort,
                    ["destination"] = $"127.0.0.1:{remotePort}",
                }, "pf-start-2");
                await plugin.Execute(explicitStartJob);

                using var dupStartJob = MakeJob(new Dictionary<string, object>
                {
                    ["action"] = "start",
                    ["port"] = secondPort,
                    ["destination"] = $"127.0.0.1:{remotePort}",
                }, "pf-start-dup");
                await plugin.Execute(dupStartJob);
                TaskResponse? dupErrResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(dupErrResp);
                Assert.AreEqual("error", dupErrResp.status);
                using (JsonDocument dupErrDoc = JsonDocument.Parse(dupErrResp.user_output.Trim()))
                {
                    Assert.AreEqual("already_running", dupErrDoc.RootElement.GetProperty("code").GetString());
                }

                using var explicitStopJob = MakeJob(new Dictionary<string, object> { ["action"] = "stop" }, "pf-stop-2");
                await plugin.Execute(explicitStopJob);
                TaskResponse? explicitStopResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(explicitStopResp);
                Assert.IsTrue(explicitStopResp.completed);
                using (JsonDocument explicitStopDoc = JsonDocument.Parse(explicitStopResp.user_output.Trim()))
                {
                    Assert.AreEqual("stop", explicitStopDoc.RootElement.GetProperty("action").GetString());
                    Assert.IsFalse(explicitStopDoc.RootElement.GetProperty("running").GetBoolean());
                }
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
