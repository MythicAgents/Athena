using System.Net.WebSockets;
using System.Reactive.Subjects;
using System.Text;
using System.Text.Json;
using Agent.Crypto;
using Agent.Managers;
using Agent.Profiles.Websocket;
using Websocket.Client;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class WebsocketProfileMockTests
    {
        private sealed class FakeWebsocketClient : IWebsocketClient
        {
            private readonly Subject<ResponseMessage> _messages = new();
            private readonly Subject<ReconnectionInfo> _reconnections = new();
            private readonly Subject<DisconnectionInfo> _disconnections = new();

            public List<string> SentMessages { get; } = new();
            public Action<string>? OnSend { get; set; }
            public bool StartSetsRunning { get; set; } = true;
            public bool IsRunning { get; set; }
            public bool IsStarted { get; private set; }
            public bool StopCalled { get; private set; }

            public Uri Url { get; set; } = new("ws://localhost/ws");
            public IObservable<ResponseMessage> MessageReceived => _messages;
            public IObservable<ReconnectionInfo> ReconnectionHappened => _reconnections;
            public IObservable<DisconnectionInfo> DisconnectionHappened => _disconnections;
            public TimeSpan? ReconnectTimeout { get; set; }
            public TimeSpan? ErrorReconnectTimeout { get; set; }
            public TimeSpan? LostReconnectTimeout { get; set; }
            public string? Name { get; set; } = "fake";
            public bool IsReconnectionEnabled { get; set; }
            public bool IsTextMessageConversionEnabled { get; set; } = true;
            public bool IsStreamDisposedAutomatically { get; set; } = true;
            public Encoding? MessageEncoding { get; set; } = Encoding.UTF8;
            public ClientWebSocket? NativeClient => null;

            public Task Start()
            {
                IsStarted = true;
                IsRunning = StartSetsRunning;
                return Task.CompletedTask;
            }

            public Task StartOrFail() => Start();

            public Task<bool> Stop(WebSocketCloseStatus status, string statusDescription)
            {
                StopCalled = true;
                IsRunning = false;
                return Task.FromResult(true);
            }

            public Task<bool> StopOrFail(WebSocketCloseStatus status, string statusDescription) => Stop(status, statusDescription);
            public Task Reconnect() => Task.CompletedTask;
            public Task ReconnectOrFail() => Task.CompletedTask;

            public void Send(string message)
            {
                SentMessages.Add(message);
                OnSend?.Invoke(message);
            }

            public void Send(byte[] message) { }
            public void Send(ArraySegment<byte> message) { }
            public Task SendInstant(string message) { Send(message); return Task.CompletedTask; }
            public Task SendInstant(byte[] message) => Task.CompletedTask;
            public Task SendAsText(byte[] message) => Task.CompletedTask;
            public Task SendAsText(ArraySegment<byte> message) => Task.CompletedTask;
            public void StreamFakeMessage(ResponseMessage message) => _messages.OnNext(message);
            public void Dispose()
            {
                _messages.Dispose();
                _reconnections.Dispose();
                _disconnections.Dispose();
            }
        }

        [TestMethod]
        public async Task Checkin_SendsEncryptedFrameAndReturnsDecryptedResponse()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            using var fakeClient = new FakeWebsocketClient();

            fakeClient.OnSend = raw =>
            {
                WebSocketMessage? outbound = JsonSerializer.Deserialize<WebSocketMessage>(raw);
                Assert.IsNotNull(outbound);
                Assert.IsTrue(outbound.client);
                string decrypted = crypto.Decrypt(outbound.data);
                StringAssert.Contains(decrypted, "\"action\":\"checkin\"");

                string replyJson = JsonSerializer.Serialize(new CheckinResponse
                {
                    status = "success",
                    action = "checkin",
                    id = "ws-callback-42",
                });
                string replyFrame = JsonSerializer.Serialize(new WebSocketMessage
                {
                    client = false,
                    data = crypto.Encrypt(replyJson),
                    tag = string.Empty,
                });
                fakeClient.StreamFakeMessage(ResponseMessage.TextMessage(replyFrame));
            };

            var profile = new Agent.Profiles.Websocket.Websocket(
                config, crypto, logger, mm, fakeClient,
                maxAttempts: 3, retryDelayMs: 1, checkinTimeoutMs: 2000);

            // Act
            CheckinResponse response = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

            // Assert
            Assert.IsTrue(fakeClient.IsStarted);
            Assert.AreEqual(1, fakeClient.SentMessages.Count);
            Assert.AreEqual("success", response.status);
            Assert.AreEqual("ws-callback-42", response.id);
        }

        [TestMethod]
        public async Task StartBeacon_SendsQueuedOutputAndDispatchesInboundTasking()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            using var fakeClient = new FakeWebsocketClient();

            var profile = new Agent.Profiles.Websocket.Websocket(
                config, crypto, logger, mm, fakeClient,
                maxAttempts: 3, retryDelayMs: 1, checkinTimeoutMs: 2000);

            // Complete check-in first so subsequent frames route to SetTaskingReceived
            fakeClient.OnSend = raw =>
            {
                string replyJson = JsonSerializer.Serialize(new CheckinResponse { status = "success", id = config.uuid! });
                string frame = JsonSerializer.Serialize(new WebSocketMessage { client = false, data = crypto.Encrypt(replyJson) });
                fakeClient.StreamFakeMessage(ResponseMessage.TextMessage(frame));
            };
            CheckinResponse chk = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });
            Assert.AreEqual("success", chk.status);

            string? capturedOutbound = null;
            var taskingTcs = new TaskCompletionSource<GetTaskingResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            profile.SetTaskingReceived += (_, args) =>
            {
                taskingTcs.TrySetResult(args.tasking_response);
                profile.StopBeacon();
            };

            fakeClient.OnSend = raw =>
            {
                WebSocketMessage? outbound = JsonSerializer.Deserialize<WebSocketMessage>(raw);
                capturedOutbound = crypto.Decrypt(outbound!.data);

                string taskJson = JsonSerializer.Serialize(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask> { new ServerTask { id = "ws-t1", command = "hostname", parameters = "{}" } },
                });
                string frame = JsonSerializer.Serialize(new WebSocketMessage { client = false, data = crypto.Encrypt(taskJson) });
                fakeClient.StreamFakeMessage(ResponseMessage.TextMessage(frame));
            };

            mm.Write("ws-queued-response", "prev-1", completed: true);

            // Act
            Task beaconTask = profile.StartBeacon();
            GetTaskingResponse tasking = await taskingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await beaconTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.IsNotNull(capturedOutbound);
            StringAssert.Contains(capturedOutbound, "ws-queued-response");
            Assert.AreEqual(1, tasking.tasks.Count);
            Assert.AreEqual("ws-t1", tasking.tasks[0].id);
        }

        [TestMethod]
        public async Task StartBeacon_WithoutPriorCheckin_SendsInitialPollAndDispatchesInboundTasking()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            using var fakeClient = new FakeWebsocketClient();

            var profile = new Agent.Profiles.Websocket.Websocket(
                config, crypto, logger, mm, fakeClient,
                maxAttempts: 3, retryDelayMs: 1, checkinTimeoutMs: 2000);

            string? capturedOutbound = null;
            var taskingTcs = new TaskCompletionSource<GetTaskingResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            profile.SetTaskingReceived += (_, args) =>
            {
                taskingTcs.TrySetResult(args.tasking_response);
                profile.StopBeacon();
            };

            fakeClient.OnSend = raw =>
            {
                WebSocketMessage? outbound = JsonSerializer.Deserialize<WebSocketMessage>(raw);
                capturedOutbound = crypto.Decrypt(outbound!.data);

                string taskJson = JsonSerializer.Serialize(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask> { new ServerTask { id = "ws-direct-1", command = "whoami", parameters = "{}" } },
                });
                string frame = JsonSerializer.Serialize(new WebSocketMessage { client = false, data = crypto.Encrypt(taskJson) });
                fakeClient.StreamFakeMessage(ResponseMessage.TextMessage(frame));
            };

            // Act — enter StartBeacon directly with no Checkin() and empty MessageManager
            Task beaconTask = profile.StartBeacon();
            GetTaskingResponse tasking = await taskingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await beaconTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.IsNotNull(capturedOutbound);
            StringAssert.Contains(capturedOutbound, "\"action\":\"get_tasking\"");
            Assert.AreEqual(1, tasking.tasks.Count);
            Assert.AreEqual("ws-direct-1", tasking.tasks[0].id);
        }
    }
}
