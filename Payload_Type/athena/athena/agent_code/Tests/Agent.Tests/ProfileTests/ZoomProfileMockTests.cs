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

        [TestMethod]
        public async Task Checkin_OAuthFailure_ReturnsFailedStatus()
        {
            // Arrange
            var config = new TestAgentConfig();
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var api = new FakeZoomApiHandler { FailOAuth = true };

            var profile = new ZoomProfile(
                config, crypto, logger, mm, api,
                oauthBase: "https://oauth.zoom.invalid",
                apiBase: "https://api.zoom.invalid/v2",
                receivePollMs: 50,
                checkinWaitMs: 500);

            try
            {
                // Act
                CheckinResponse response = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

                // Assert
                Assert.AreEqual("failed", response.status);
                Assert.AreEqual(0, api.PostedEnvelopes.Count);
            }
            finally
            {
                profile.StopBeacon();
            }
        }

        [TestMethod]
        public async Task ListChatMessages_FollowsNextPageTokenAcrossMoreThan50Chunks()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var api = new FakeZoomApiHandler { PageSizeLimit = 50 };

            const int chunkCount = 55;
            bool taskQueued = false;

            api.OnAgentEnvelopePosted = env =>
            {
                string corr = env.GetProperty("c").GetString()!;
                if (!taskQueued && env.GetProperty("t").GetString() == "O")
                {
                    if (!api.ChannelMessages.ContainsKey("chk-1") && api.PostedEnvelopes.Count == 1)
                    {
                        string checkinEnc = crypto.Encrypt(JsonSerializer.Serialize(new CheckinResponse
                        {
                            status = "success",
                            action = "checkin",
                            id = config.uuid!,
                        }));
                        api.EnqueueInboundMessage("chk-1", JsonSerializer.Serialize(new { t = "I", c = corr, j = "chk-job", s = 0, n = 1, d = checkinEnc }));
                        return;
                    }

                    taskQueued = true;
                    string taskEnc = crypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
                    {
                        action = "get_tasking",
                        tasks = new List<ServerTask> { new ServerTask { id = "zoom-paginated-task", command = "upload", parameters = new string('P', 1200) } },
                    }));

                    int chunkLen = Math.Max(1, (taskEnc.Length + chunkCount - 1) / chunkCount);
                    for (int i = 0; i < chunkCount; i++)
                    {
                        int start = i * chunkLen;
                        string part = start >= taskEnc.Length
                            ? string.Empty
                            : taskEnc.Substring(start, Math.Min(chunkLen, taskEnc.Length - start));
                        api.EnqueueInboundMessage(
                            $"chunk-{i:D3}",
                            JsonSerializer.Serialize(new { t = "I", c = corr, j = "paginated-job", s = i, n = chunkCount, d = part }));
                    }
                }
            };

            var profile = new ZoomProfile(
                config, crypto, logger, mm, api,
                oauthBase: "https://oauth.zoom.invalid",
                apiBase: "https://api.zoom.invalid/v2",
                userId: "svc-c2@example.com",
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
                Assert.AreEqual(1, tasking.tasks.Count);
                Assert.AreEqual("zoom-paginated-task", tasking.tasks[0].id);
                Assert.IsTrue(
                    api.ListRequestUris.Any(uri => uri.Query.Contains("next_page_token=page%2Boffset%3D50", StringComparison.Ordinal)),
                    "Expected paginated GET request with URL-encoded next_page_token.");
                string[] deleted = api.DeletedMessageIds.ToArray();
                for (int i = 0; i < chunkCount; i++)
                {
                    CollectionAssert.Contains(deleted, $"chunk-{i:D3}");
                }
            }
            finally
            {
                profile.StopBeacon();
            }
        }

        [TestMethod]
        public async Task ListChatMessages_IncludesRollingUtcWindowAcrossMidnight()
        {
            // Arrange: 5 seconds past UTC midnight on 2026-06-02
            DateTime fixedUtcNow = new DateTime(2026, 6, 2, 0, 0, 5, DateTimeKind.Utc);
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var api = new FakeZoomApiHandler();

            api.OnAgentEnvelopePosted = env =>
            {
                string corr = env.GetProperty("c").GetString()!;
                string replyEnc = crypto.Encrypt(JsonSerializer.Serialize(new CheckinResponse
                {
                    status = "success",
                    action = "checkin",
                    id = "zoom-midnight-agent",
                }));
                api.EnqueueInboundMessage("mid-1", JsonSerializer.Serialize(new { t = "I", c = corr, j = "mid-job", s = 0, n = 1, d = replyEnc }));
            };

            var profile = new ZoomProfile(
                config, crypto, logger, mm, api,
                oauthBase: "https://oauth.zoom.invalid",
                apiBase: "https://api.zoom.invalid/v2",
                userId: "svc+c2@example.com",
                channelId: "chan-42",
                receivePollMs: 10,
                checkinWaitMs: 5000,
                utcNowProvider: () => fixedUtcNow);

            try
            {
                // Act
                CheckinResponse response = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

                // Assert
                Assert.AreEqual("success", response.status);
                Assert.IsTrue(api.ListRequestUris.TryPeek(out Uri? listUri));
                NameValueCollection query = HttpUtility.ParseQueryString(listUri!.Query);
                Assert.AreEqual("chan-42", query["to_channel"]);
                Assert.AreEqual("50", query["page_size"]);
                Assert.AreEqual("2026-06-01T00:00:05Z", query["from"], "from should look back 24h across UTC midnight.");
                Assert.AreEqual("2026-06-02T00:05:05Z", query["to"], "to should include UTC clock skew buffer.");
                StringAssert.Contains(listUri.AbsolutePath, "/chat/users/svc%2Bc2%40example.com/messages");
            }
            finally
            {
                profile.StopBeacon();
            }
        }

        [TestMethod]
        public async Task Checkin_RejectsMeUserIdWithoutCallingZoomApi()
        {
            // Arrange
            var config = new TestAgentConfig();
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var api = new FakeZoomApiHandler();

            var profile = new ZoomProfile(
                config, crypto, logger, mm, api,
                oauthBase: "https://oauth.zoom.invalid",
                apiBase: "https://api.zoom.invalid/v2",
                userId: "me",
                receivePollMs: 25,
                checkinWaitMs: 250);

            try
            {
                // Act
                CheckinResponse response = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

                // Assert
                Assert.AreEqual("failed", response.status);
                Assert.AreEqual(0, api.OAuthCalls);
                Assert.AreEqual(0, api.PostedEnvelopes.Count);
                Assert.IsFalse(api.ObservedPaths.Any(p => p.Contains("/chat/users/me/", StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                profile.StopBeacon();
            }
        }
    }
}
