using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Agent.Crypto;
using Agent.Managers;
using Agent.Profiles;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class ZoomProfileMockTests
    {
        private sealed class FakeZoomApiHandler : HttpMessageHandler
        {
            private int _messageCounter;
            public int OAuthCalls { get; private set; }
            public ConcurrentQueue<string> PostedEnvelopes { get; } = new();
            public ConcurrentDictionary<string, string> ChannelMessages { get; } = new();
            public ConcurrentQueue<string> DeletedMessageIds { get; } = new();
            public ConcurrentQueue<Uri> ListRequestUris { get; } = new();
            public ConcurrentQueue<string> ObservedPaths { get; } = new();
            public int PageSizeLimit { get; set; } = 50;
            public bool FailOAuth { get; set; }
            public Action<JsonElement>? OnAgentEnvelopePosted { get; set; }

            public void EnqueueInboundMessage(string id, string envelopeJson)
            {
                ChannelMessages[id] = envelopeJson;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri!.AbsolutePath;
                ObservedPaths.Enqueue(path);

                // OAuth token endpoint
                if (path.EndsWith("/token", StringComparison.Ordinal))
                {
                    OAuthCalls++;
                    if (FailOAuth)
                    {
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    }

                    Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
                    string tokenBody = JsonSerializer.Serialize(new { access_token = "zoom-test-token", expires_in = 3600 });
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(tokenBody, Encoding.UTF8, "application/json")
                    };
                }

                // Server-to-Server OAuth rejects /chat/users/me/... with Error 1001
                if (path.Contains("/chat/users/me/", StringComparison.OrdinalIgnoreCase))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{\"code\":1001,\"message\":\"User does not exist: me.\"}", Encoding.UTF8, "application/json")
                    };
                }

                Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
                Assert.AreEqual("zoom-test-token", request.Headers.Authorization?.Parameter);

                // POST chat message
                if (request.Method == HttpMethod.Post && path.EndsWith("/messages", StringComparison.Ordinal))
                {
                    string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                    using JsonDocument doc = JsonDocument.Parse(body);
                    string envelopeText = doc.RootElement.GetProperty("message").GetString()!;
                    PostedEnvelopes.Enqueue(envelopeText);

                    using JsonDocument envDoc = JsonDocument.Parse(envelopeText);
                    OnAgentEnvelopePosted?.Invoke(envDoc.RootElement.Clone());

                    string msgId = $"out-{Interlocked.Increment(ref _messageCounter)}";
                    return new HttpResponseMessage(HttpStatusCode.Created)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { id = msgId }), Encoding.UTF8, "application/json")
                    };
                }

                // GET list messages (with pagination via next_page_token)
                if (request.Method == HttpMethod.Get && path.EndsWith("/messages", StringComparison.Ordinal))
                {
                    ListRequestUris.Enqueue(request.RequestUri!);
                    NameValueCollection query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
                    string? pageToken = query["next_page_token"];

                    var ordered = ChannelMessages.OrderBy(kvp => kvp.Key, StringComparer.Ordinal).ToList();
                    int offset = 0;
                    if (!string.IsNullOrEmpty(pageToken) && pageToken.StartsWith("page+offset=", StringComparison.Ordinal))
                    {
                        offset = int.Parse(pageToken.Split('=', 2)[1]);
                    }

                    var pageItems = ordered.Skip(offset).Take(PageSizeLimit)
                        .Select(kvp => new { id = kvp.Key, message = kvp.Value })
                        .ToArray();
                    string nextToken = offset + PageSizeLimit < ordered.Count
                        ? $"page+offset={offset + PageSizeLimit}"
                        : string.Empty;

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { messages = pageItems, next_page_token = nextToken }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                // DELETE message
                if (request.Method == HttpMethod.Delete && path.Contains("/messages/", StringComparison.Ordinal))
                {
                    string id = Uri.UnescapeDataString(path.Split("/messages/", 2)[1]);
                    DeletedMessageIds.Enqueue(id);
                    ChannelMessages.TryRemove(id, out _);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        [TestMethod]
        public async Task Checkin_AuthenticatesOncePostsEnvelopeReassemblesReplyAndDeletesMessage()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var api = new FakeZoomApiHandler();

            string? observedCorrelationId = null;
            api.OnAgentEnvelopePosted = env =>
            {
                observedCorrelationId = env.GetProperty("c").GetString();
                string replyJson = JsonSerializer.Serialize(new CheckinResponse
                {
                    status = "success",
                    action = "checkin",
                    id = "zoom-agent-id",
                });
                string encryptedReply = crypto.Encrypt(replyJson);
                string serverEnvelope = JsonSerializer.Serialize(new
                {
                    t = "I",
                    c = observedCorrelationId,
                    j = "job-checkin-1",
                    s = 0,
                    n = 1,
                    d = encryptedReply,
                });
                api.EnqueueInboundMessage("in-1", serverEnvelope);
            };

            var profile = new ZoomProfile(
                config, crypto, logger, mm, api,
                oauthBase: "https://oauth.zoom.invalid",
                apiBase: "https://api.zoom.invalid/v2",
                receivePollMs: 10,
                checkinWaitMs: 5000);

            try
            {
                // Act
                CheckinResponse response = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

                // Assert
                Assert.AreEqual("success", response.status);
                Assert.AreEqual("zoom-agent-id", response.id);
                Assert.AreEqual(1, api.OAuthCalls, "OAuth token should be cached across send/list/delete calls.");
                Assert.IsFalse(string.IsNullOrEmpty(observedCorrelationId));
                CollectionAssert.Contains(api.DeletedMessageIds.ToArray(), "in-1");
            }
            finally
            {
                profile.StopBeacon();
            }
        }

        [TestMethod]
        public async Task StartBeacon_ChunksLargeOutboundPayloadAndReassemblesMultiChunkInboundTasking()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var api = new FakeZoomApiHandler();

            // Queue a large task output so encrypted payload exceeds Zoom's 3000-char chunk size
            mm.Write(new string('Z', 4000), "big-task", completed: true);

            int outboundChunksSeen = 0;
            bool replied = false;
            api.OnAgentEnvelopePosted = env =>
            {
                string corr = env.GetProperty("c").GetString()!;
                string dir = env.GetProperty("t").GetString()!;
                int totalChunks = env.GetProperty("n").GetInt32();

                if (dir == "O" && totalChunks == 1 && !replied)
                {
                    // Checkin envelope
                    string checkinEnc = crypto.Encrypt(JsonSerializer.Serialize(new CheckinResponse
                    {
                        status = "success",
                        action = "checkin",
                        id = config.uuid!,
                    }));
                    api.EnqueueInboundMessage("chk-1", JsonSerializer.Serialize(new { t = "I", c = corr, j = "chk-job", s = 0, n = 1, d = checkinEnc }));
                    return;
                }

                if (dir == "O" && totalChunks > 1)
                {
                    outboundChunksSeen++;
                    if (outboundChunksSeen == totalChunks && !replied)
                    {
                        replied = true;
                        // Split inbound tasking across 2 out-of-order chunks to verify reassembly
                        string taskEnc = crypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
                        {
                            action = "get_tasking",
                            tasks = new List<ServerTask> { new ServerTask { id = "zoom-t1", command = "whoami", parameters = "{}" } },
                        }));
                        int mid = taskEnc.Length / 2;
                        api.EnqueueInboundMessage("tsk-part2", JsonSerializer.Serialize(new { t = "I", c = corr, j = "task-job", s = 1, n = 2, d = taskEnc[mid..] }));
                        api.EnqueueInboundMessage("tsk-part1", JsonSerializer.Serialize(new { t = "I", c = corr, j = "task-job", s = 0, n = 2, d = taskEnc[..mid] }));
                    }
                }
            };

            var profile = new ZoomProfile(
                config, crypto, logger, mm, api,
                oauthBase: "https://oauth.zoom.invalid",
                apiBase: "https://api.zoom.invalid/v2",
                receivePollMs: 10,
                checkinWaitMs: 5000);

            var taskReceived = new TaskCompletionSource<GetTaskingResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            profile.SetTaskingReceived += (_, args) =>
            {
                taskReceived.TrySetResult(args.tasking_response);
                profile.StopBeacon();
            };

            try
            {
                // Act
                CheckinResponse checkin = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });
                Assert.AreEqual("success", checkin.status);

                Task beaconTask = profile.StartBeacon();
                GetTaskingResponse tasking = await taskReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await beaconTask.WaitAsync(TimeSpan.FromSeconds(5));

                // Assert
                Assert.IsTrue(outboundChunksSeen >= 2, $"Expected multi-chunk outbound payload, saw {outboundChunksSeen} chunks.");
                Assert.AreEqual(1, tasking.tasks.Count);
                Assert.AreEqual("zoom-t1", tasking.tasks[0].id);
                CollectionAssert.Contains(api.DeletedMessageIds.ToArray(), "tsk-part1");
                CollectionAssert.Contains(api.DeletedMessageIds.ToArray(), "tsk-part2");
            }
            finally
            {
                profile.StopBeacon();
            }
        }
    }
}
