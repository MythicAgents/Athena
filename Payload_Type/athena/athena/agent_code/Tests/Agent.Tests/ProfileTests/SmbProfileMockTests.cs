using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Agent.Crypto;
using Agent.Managers;
using Agent.Profiles;
using Agent.Utilities;
using H.Formatters;
using H.Pipes;
using H.Pipes.Args;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class SmbProfileMockTests
    {
        private sealed class FakePipeServer : IPipeServer<SmbMessage>
        {
            public string PipeName => "fake-smb-pipe";
            public Func<string, NamedPipeServerStream>? CreatePipeStreamFunc { get; set; }
            public Action<NamedPipeServerStream>? PipeStreamInitializeAction { get; set; }
            public bool IsStarted { get; private set; }
            public IFormatter Formatter => null!;

            public event EventHandler<ConnectionEventArgs<SmbMessage>>? ClientConnected;
            public event EventHandler<ConnectionEventArgs<SmbMessage>>? ClientDisconnected;
            public event EventHandler<ConnectionMessageEventArgs<SmbMessage?>>? MessageReceived;
            event EventHandler<ExceptionEventArgs>? IPipeConnection<SmbMessage>.ExceptionOccurred { add { } remove { } }

            public ConcurrentQueue<SmbMessage> WrittenMessages { get; } = new();
            public Action<SmbMessage>? OnWrite { get; set; }

            public Task StartAsync(CancellationToken cancellationToken = default)
            {
                IsStarted = true;
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken = default)
            {
                IsStarted = false;
                return Task.CompletedTask;
            }

            public Task WriteAsync(SmbMessage value, CancellationToken cancellationToken = default)
            {
                // Snapshot fields since SmbProfile mutates a single SmbMessage instance across chunks
                var copy = new SmbMessage
                {
                    guid = value.guid,
                    message_type = value.message_type,
                    delegate_message = value.delegate_message,
                    final = value.final,
                    agent_guid = value.agent_guid,
                };
                WrittenMessages.Enqueue(copy);
                OnWrite?.Invoke(copy);
                return Task.CompletedTask;
            }

            public void SimulateConnect()
            {
                var dummyConn = (PipeConnection<SmbMessage>)RuntimeHelpers.GetUninitializedObject(typeof(PipeConnection<SmbMessage>));
                ClientConnected?.Invoke(this, new ConnectionEventArgs<SmbMessage>(dummyConn));
            }

            public void SimulateDisconnect()
            {
                var dummyConn = (PipeConnection<SmbMessage>)RuntimeHelpers.GetUninitializedObject(typeof(PipeConnection<SmbMessage>));
                ClientDisconnected?.Invoke(this, new ConnectionEventArgs<SmbMessage>(dummyConn));
            }

            public void SimulateMessage(SmbMessage message)
            {
                var dummyConn = (PipeConnection<SmbMessage?>)RuntimeHelpers.GetUninitializedObject(typeof(PipeConnection<SmbMessage?>));
                MessageReceived?.Invoke(this, new ConnectionMessageEventArgs<SmbMessage?>(dummyConn, message));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private static void SendChunkedInbound(FakePipeServer server, string encryptedPayload, string agentGuid)
        {
            List<string> parts = encryptedPayload.SplitByLength(4000).ToList();
            string msgGuid = Guid.NewGuid().ToString();
            for (int i = 0; i < parts.Count; i++)
            {
                server.SimulateMessage(new SmbMessage
                {
                    guid = msgGuid,
                    message_type = "chunked_message",
                    delegate_message = parts[i],
                    final = i == parts.Count - 1,
                    agent_guid = agentGuid,
                });
            }
        }

        [TestMethod]
        public async Task CheckinAndBeacon_OverMockedPipeServer_ChunksEncryptsAndDispatchesTasking()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            await using var fakeServer = new FakePipeServer();
            var profile = new SmbProfile(config, crypto, logger, mm, fakeServer, checkinTimeoutMs: 5000);

            var partialOutbound = new ConcurrentDictionary<string, StringBuilder>();
            var outboundChunkCounts = new ConcurrentDictionary<string, int>();
            var receivedPlaintexts = new ConcurrentQueue<(string Plaintext, int Chunks)>();
            var receivedSignal = new SemaphoreSlim(0);

            fakeServer.OnWrite = msg =>
            {
                if (msg.message_type != "chunked_message")
                {
                    return;
                }

                StringBuilder sb = partialOutbound.GetOrAdd(msg.guid, _ => new StringBuilder());
                sb.Append(msg.delegate_message);
                int count = outboundChunkCounts.AddOrUpdate(msg.guid, 1, (_, c) => c + 1);
                if (msg.final)
                {
                    partialOutbound.TryRemove(msg.guid, out _);
                    string decrypted = crypto.Decrypt(sb.ToString());
                    if (!string.IsNullOrEmpty(decrypted))
                    {
                        receivedPlaintexts.Enqueue((decrypted, count));
                        receivedSignal.Release();
                    }
                }
            };

            try
            {
                Assert.IsTrue(fakeServer.IsStarted);
                fakeServer.SimulateConnect();

                // Act 1 — Checkin (Checkin blocks synchronously on ManualResetEventSlim.Wait after WriteAsync)
                Task<CheckinResponse> checkinTask = Task.Run(() => profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! }));
                Assert.IsTrue(await receivedSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Mocked pipe did not receive checkin payload.");
                Assert.IsTrue(receivedPlaintexts.TryDequeue(out var checkinMsg));
                StringAssert.Contains(checkinMsg.Plaintext, "\"action\":\"checkin\"");

                string checkinReplyEnc = crypto.Encrypt(JsonSerializer.Serialize(new CheckinResponse
                {
                    status = "success",
                    action = "checkin",
                    id = "smb-callback-99",
                }));
                SendChunkedInbound(fakeServer, checkinReplyEnc, config.uuid!);

                CheckinResponse checkinResp = await checkinTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual("success", checkinResp.status);
                Assert.AreEqual("smb-callback-99", checkinResp.id);

                // Act 2 — Large beacon response (>4000 chars forces multi-chunk SmbMessage) + multi-chunk inbound tasking
                mm.Write(new string('S', 5000), "smb-big", completed: true);
                var taskingTcs = new TaskCompletionSource<GetTaskingResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                profile.SetTaskingReceived += (_, args) =>
                {
                    taskingTcs.TrySetResult(args.tasking_response);
                    profile.StopBeacon();
                };

                Task beaconTask = profile.StartBeacon();
                Assert.IsTrue(await receivedSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Mocked pipe did not receive chunked beacon payload.");
                Assert.IsTrue(receivedPlaintexts.TryDequeue(out var beaconMsg));
                Assert.IsTrue(beaconMsg.Chunks >= 2, $"Expected multi-chunk outbound payload, got {beaconMsg.Chunks} chunk(s).");
                StringAssert.Contains(beaconMsg.Plaintext, new string('S', 100));

                string taskingReplyEnc = crypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask>
                    {
                        new ServerTask { id = "smb-t1", command = "echo", parameters = new string('P', 4500) }
                    },
                }));
                SendChunkedInbound(fakeServer, taskingReplyEnc, config.uuid!);

                GetTaskingResponse tasking = await taskingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await beaconTask.WaitAsync(TimeSpan.FromSeconds(5));

                // Assert
                Assert.AreEqual(1, tasking.tasks.Count);
                Assert.AreEqual("smb-t1", tasking.tasks[0].id);
                Assert.AreEqual(4500, tasking.tasks[0].parameters.Length);
                Assert.IsTrue(fakeServer.WrittenMessages.Any(m => m.message_type == "success"), "Expected SMB profile to emit 'success' control frames.");
            }
            finally
            {
                profile.StopBeacon();
            }
        }

        [TestMethod]
        public async Task Checkin_StoppedBeforeClientConnects_ReturnsFailedStatus()
        {
            // Arrange
            var config = new TestAgentConfig();
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            await using var fakeServer = new FakePipeServer();
            var profile = new SmbProfile(config, crypto, logger, mm, fakeServer, checkinTimeoutMs: 500);

            // Act
            profile.StopBeacon();
            CheckinResponse response = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

            // Assert
            Assert.AreEqual("failed", response.status);
        }

        [TestMethod]
        public async Task ClientDisconnect_ClearsPartialChunksAndAllowsCleanReconnect()
        {
            // Arrange
            var config = new TestAgentConfig();
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            await using var fakeServer = new FakePipeServer();
            var profile = new SmbProfile(config, crypto, logger, mm, fakeServer, checkinTimeoutMs: 2000);

            try
            {
                fakeServer.SimulateConnect();

                // Feed an incomplete chunk, then disconnect (should discard stale buffer)
                string staleGuid = Guid.NewGuid().ToString();
                fakeServer.SimulateMessage(new SmbMessage
                {
                    guid = staleGuid,
                    message_type = "chunked_message",
                    delegate_message = "CORRUPT_PREFIX_",
                    final = false,
                    agent_guid = config.uuid!,
                });
                fakeServer.SimulateDisconnect();

                // Reconnect and send a valid checkin response reusing the same message guid
                var checkinSent = new SemaphoreSlim(0);
                fakeServer.OnWrite = msg =>
                {
                    if (msg.message_type == "chunked_message" && msg.final)
                    {
                        checkinSent.Release();
                    }
                };
                fakeServer.SimulateConnect();
                Task<CheckinResponse> checkinTask = Task.Run(() => profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! }));
                Assert.IsTrue(await checkinSent.WaitAsync(TimeSpan.FromSeconds(5)));

                string replyEnc = crypto.Encrypt(JsonSerializer.Serialize(new CheckinResponse
                {
                    status = "success",
                    action = "checkin",
                    id = "smb-reconnected",
                }));
                fakeServer.SimulateMessage(new SmbMessage
                {
                    guid = staleGuid,
                    message_type = "chunked_message",
                    delegate_message = replyEnc,
                    final = true,
                    agent_guid = config.uuid!,
                });

                CheckinResponse resp = await checkinTask.WaitAsync(TimeSpan.FromSeconds(5));

                // Assert
                Assert.AreEqual("success", resp.status);
                Assert.AreEqual("smb-reconnected", resp.id);
            }
            finally
            {
                profile.StopBeacon();
            }
        }
    }
}
