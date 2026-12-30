using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Agent.Crypto;
using Agent.Interfaces;
using Agent.Managers;
using Agent.Models;
using Agent.Profiles;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class TcpProfileMockTests
    {
        [TestMethod]
        public async Task FrameCodec_MultiChunkEmptyEofMalformedAndUuidExtraction()
        {
            // Arrange — multi-chunk message
            string uuid = Guid.NewGuid().ToString();
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(uuid + new string('Z', 500)));
            using var ms = new MemoryStream();

            // Act
            await TcpFrameCodec.WriteFramedMessageAsync(ms, payload, CancellationToken.None, chunkSize: 120);
            byte[] wire = ms.ToArray();

            // Assert header layout
            uint firstFramedSize = BinaryPrimitives.ReadUInt32BigEndian(wire.AsSpan(0, 4));
            uint totalChunks = BinaryPrimitives.ReadUInt32BigEndian(wire.AsSpan(4, 4));
            uint firstChunkIdx = BinaryPrimitives.ReadUInt32BigEndian(wire.AsSpan(8, 4));
            Assert.AreEqual(128u, firstFramedSize);
            Assert.IsTrue(totalChunks >= 5u);
            Assert.AreEqual(0u, firstChunkIdx);

            ms.Position = 0;
            string? reassembled = await TcpFrameCodec.ReadFramedMessageAsync(ms, CancellationToken.None);
            Assert.AreEqual(payload, reassembled);
            Assert.IsTrue(TcpFrameCodec.TryExtractAgentUuid(reassembled!, out string extractedUuid));
            Assert.AreEqual(uuid, extractedUuid);

            // Empty payload sends 1 chunk with framedSize == 8
            using var emptyMs = new MemoryStream();
            await TcpFrameCodec.WriteFramedMessageAsync(emptyMs, string.Empty, CancellationToken.None);
            Assert.AreEqual(12, emptyMs.Length);
            emptyMs.Position = 0;
            Assert.AreEqual(string.Empty, await TcpFrameCodec.ReadFramedMessageAsync(emptyMs, CancellationToken.None));

            // Clean EOF returns null
            Assert.IsNull(await TcpFrameCodec.ReadFramedMessageAsync(emptyMs, CancellationToken.None));

            // Malformed header (< 8) throws InvalidDataException
            byte[] badHeader = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(badHeader.AsSpan(0, 4), 4u);
            using var badMs = new MemoryStream(badHeader);
            await Assert.ThrowsExceptionAsync<InvalidDataException>(
                () => TcpFrameCodec.ReadFramedMessageAsync(badMs, CancellationToken.None));
        }

        [TestMethod]
        public async Task TcpProfileAndPlugin_EndToEndLinkForwardUnlinkAndRelink()
        {
            // Arrange — child TcpProfile listening on loopback ephemeral port
            string parentUuid = Guid.NewGuid().ToString();
            string initialChildUuid = Guid.NewGuid().ToString();
            string callbackChildUuid = Guid.NewGuid().ToString();

            var childConfig = new TestAgentConfig { uuid = initialChildUuid, sleep = 0, jitter = 0 };
            var childLogger = new TestLogger();
            var childCrypto = new AgentCrypto(childConfig, childLogger);
            var childMessages = new MessageManager(childLogger);
            await using var transport = new SocketTcpServerTransport(port: 0, localhostOnly: true, childLogger, chunkSize: 1024);
            // The profile binds its listener lazily in Checkin/StartBeacon; this test
            // owns the transport, so start it eagerly to obtain the ephemeral port.
            transport.Start(CancellationToken.None);
            var childProfile = new TcpProfile(
                childConfig,
                childCrypto,
                childLogger,
                childMessages,
                new TcpProfileConfig { Port = 0, LocalhostOnly = true },
                transport,
                checkinTimeoutMs: 5000);
            int port = childProfile.BoundPort;
            Assert.IsTrue(port > 0);

            var parentMessages = new TestMessageManager();
            var parentConfig = new TestAgentConfig { uuid = parentUuid };
            IPlugin? loaded = new PluginLoader(parentMessages, parentConfig).LoadPluginFromDisk("tcp");
            Assert.IsNotNull(loaded, "Failed to load tcp plugin.");
            var forwarder = (IForwarderPlugin)loaded;

            try
            {
                // Act 1 — Child starts waiting for checkin; parent links and receives initial Checkin delegate frame.
                Task<CheckinResponse> checkinTask = childProfile.Checkin(new Checkin { action = "checkin", uuid = initialChildUuid });

                using var linkJob = MakeJob("tcp", new Dictionary<string, object>
                {
                    ["action"] = "link",
                    ["hostname"] = "127.0.0.1",
                    ["port"] = port,
                }, "tcp-link-1");
                await forwarder.Execute(linkJob);

                EdgeResponse? linkResp = JsonSerializer.Deserialize<EdgeResponse>(parentMessages.GetRecentOutput());
                Assert.IsNotNull(linkResp);
                Assert.IsTrue(linkResp.completed);
                Assert.AreEqual(1, linkResp.edges.Count);
                Assert.AreEqual("add", linkResp.edges[0].action);
                Assert.AreEqual("tcp", linkResp.edges[0].c2_profile);
                Assert.AreEqual(parentUuid, linkResp.edges[0].source);
                Assert.AreEqual(initialChildUuid, linkResp.edges[0].destination);
                Assert.IsNotNull(linkResp.process_response);

                // Verify the initial checkin frame was forwarded as a delegate message (not swallowed).
                DelegateMessage? checkinDm = parentMessages.GetDelegates().SingleOrDefault();
                Assert.IsNotNull(checkinDm);
                Assert.AreEqual("tcp", checkinDm.c2_profile);
                Assert.AreEqual(initialChildUuid, checkinDm.uuid);
                StringAssert.Contains(childCrypto.Decrypt(checkinDm.message), "\"action\":\"checkin\"");

                // Act 2 — Mythic replies with CheckinResponse and new callback UUID.
                string checkinReplyEnc = childCrypto.Encrypt(JsonSerializer.Serialize(new CheckinResponse
                {
                    status = "success",
                    action = "checkin",
                    id = callbackChildUuid,
                }));
                await forwarder.ForwardDelegate(new DelegateMessage
                {
                    c2_profile = "tcp",
                    uuid = initialChildUuid,
                    new_uuid = callbackChildUuid,
                    message = checkinReplyEnc,
                });

                CheckinResponse checkinResp = await checkinTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual("success", checkinResp.status);
                Assert.AreEqual(callbackChildUuid, checkinResp.id);
                childConfig.uuid = callbackChildUuid;

                // Act 3 — Multi-chunk beacon output + tasking dispatch
                var taskingTcs = new TaskCompletionSource<GetTaskingResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                childProfile.SetTaskingReceived += (_, args) => taskingTcs.TrySetResult(args.tasking_response);
                childMessages.Write(new string('T', 2500), "big-task", completed: true);
                Task beaconTask = childProfile.StartBeacon();

                DelegateMessage? beaconDm = await WaitForDelegateCountAsync(parentMessages, expectedCount: 2, TimeSpan.FromSeconds(5));
                Assert.IsNotNull(beaconDm);
                StringAssert.Contains(childCrypto.Decrypt(beaconDm.message), new string('T', 200));

                string taskingEnc = childCrypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = [new ServerTask { id = "tcp-t1", command = "whoami", parameters = "{}" }],
                }));
                await forwarder.ForwardDelegate(new DelegateMessage
                {
                    c2_profile = "tcp",
                    uuid = callbackChildUuid,
                    message = taskingEnc,
                });

                GetTaskingResponse receivedTasking = await taskingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual("tcp-t1", receivedTasking.tasks[0].id);

                // Act 4 — list & mismatched unlink rejection
                using var listJob = MakeJob("tcp", new Dictionary<string, object> { ["action"] = "list" }, "tcp-list-1");
                await forwarder.Execute(listJob);
                TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(parentMessages.GetRecentOutput());
                Assert.IsNotNull(listResp);
                StringAssert.Contains(listResp.user_output, callbackChildUuid);

                using var wrongUnlink = MakeJob("tcp", new Dictionary<string, object>
                {
                    ["action"] = "unlink",
                    ["hostname"] = "wrong-host",
                }, "tcp-unlink-wrong");
                await forwarder.Execute(wrongUnlink);
                TaskResponse? wrongResp = JsonSerializer.Deserialize<TaskResponse>(parentMessages.GetRecentOutput());
                Assert.AreEqual("error", wrongResp!.status);

                // Act 5 — Unlink using pre-checkin UUID emits remove edge
                using var unlinkJob = MakeJob("tcp", new Dictionary<string, object>
                {
                    ["action"] = "unlink",
                    ["hostname"] = initialChildUuid,
                }, "tcp-unlink-1");
                await forwarder.Execute(unlinkJob);
                EdgeResponse? unlinkResp = JsonSerializer.Deserialize<EdgeResponse>(parentMessages.GetRecentOutput());
                Assert.IsNotNull(unlinkResp);
                Assert.AreEqual("remove", unlinkResp.edges[0].action);
                Assert.AreEqual(callbackChildUuid, unlinkResp.edges[0].destination);

                // Act 6 — Re-link: already-checked-in child immediately sends a frame with callbackChildUuid.
                using var relinkJob = MakeJob("tcp", new Dictionary<string, object>
                {
                    ["action"] = "link",
                    ["hostname"] = "127.0.0.1",
                    ["port"] = port,
                }, "tcp-link-2");
                await forwarder.Execute(relinkJob);

                EdgeResponse? relinkResp = JsonSerializer.Deserialize<EdgeResponse>(parentMessages.GetRecentOutput());
                Assert.IsNotNull(relinkResp);
                Assert.AreEqual("add", relinkResp.edges[0].action);
                Assert.AreEqual(callbackChildUuid, relinkResp.edges[0].destination);

                childProfile.StopBeacon();
                await beaconTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                childProfile.StopBeacon();
            }
        }

        [TestMethod]
        public async Task SocketTcpServerTransport_RapidStopThenRestart_RebindsWithoutAddressInUse()
        {
            // Arrange
            var logger = new TestLogger();
            await using var transport = new SocketTcpServerTransport(port: 0, localhostOnly: true, logger, chunkSize: 1024);
            using var firstCts = new CancellationTokenSource();
            transport.Start(firstCts.Token);
            Assert.IsTrue(transport.BoundPort > 0);

            // Act — cancel and immediately restart: the previous listener socket must
            // be retired synchronously (its accept task may not have unwound yet), or
            // the rebind fails with AddressAlreadyInUse.
            firstCts.Cancel();
            using var secondCts = new CancellationTokenSource();
            transport.Start(secondCts.Token);
            Assert.IsTrue(transport.BoundPort > 0);

            // Assert — the rebound listener accepts a connection.
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, transport.BoundPort, secondCts.Token);
            bool connected = await transport.WaitForConnectionAsync(secondCts.Token);
            Assert.IsTrue(connected);

            secondCts.Cancel();
        }

        private static ServerJob MakeJob(string cmd, Dictionary<string, object> args, string taskId) =>
            new(new ServerTask
            {
                id = taskId,
                command = cmd,
                parameters = JsonSerializer.Serialize(args),
            });

        private static async Task<DelegateMessage?> WaitForDelegateCountAsync(
            TestMessageManager mm,
            int expectedCount,
            TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                List<DelegateMessage> list = mm.GetDelegates();
                if (list.Count >= expectedCount)
                {
                    return list[^1];
                }

                await Task.Delay(20);
            }

            return null;
        }
    }
}
