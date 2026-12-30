using System.Net;
using System.Text;
using System.Text.Json;
using Agent.Crypto;
using Agent.Managers;
using Agent.Profiles;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class HttpxProfileMockTests
    {
        private sealed class FakeHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
            public List<(HttpMethod Method, Uri Uri, HttpRequestMessage Request, byte[] Body)> Requests { get; } = new();

            public FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                byte[] body = request.Content is not null
                    ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
                    : [];
                Requests.Add((request.Method, request.RequestUri!, request, body));
                return await _handler(request, cancellationToken);
            }
        }

        [TestMethod]
        public void Transforms_AllSevenActions_RoundTripChainedAndMatchGoBase64UrlPadding()
        {
            // Arrange
            byte[] original = Encoding.UTF8.GetBytes("{\"msg\":\"hello+world/test=1\"}");
            HttpxTransformStep[] steps =
            [
                new("base64", ""),
                new("xor", "s3cr3t"),
                new("netbios", ""),
                new("netbiosu", ""),
                new("base64url", ""),
                new("prepend", "PRE_"),
                new("append", "_SUF"),
            ];

            // Act
            byte[] encoded = HttpxTransforms.ApplyClientTransforms(original, steps);
            string encodedText = Encoding.ASCII.GetString(encoded);
            byte[] decoded = HttpxTransforms.ReverseServerTransforms(encoded, steps);

            // Assert
            StringAssert.StartsWith(encodedText, "PRE_");
            StringAssert.EndsWith(encodedText, "_SUF");
            CollectionAssert.AreEqual(original, decoded);

            // Verify Go base64.URLEncoding '=' padding is preserved on forward transform.
            byte[] b64Url = HttpxTransforms.ApplyClientTransforms("a"u8.ToArray(), [new("base64url", "")]);
            Assert.AreEqual("YQ==", Encoding.ASCII.GetString(b64Url));
            byte[] b64UrlDecoded = HttpxTransforms.ReverseServerTransforms("YQ"u8.ToArray(), [new("base64url", "")]);
            CollectionAssert.AreEqual("a"u8.ToArray(), b64UrlDecoded);
        }

        [TestMethod]
        public async Task SendAsync_CookieQueryHeaderAndBody_PlacePayloadsAndApplyDomainSpecificHeaders()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);

            HttpxTransformStep[] clientTransforms = [new("base64url", ""), new("prepend", "tok:")];
            HttpxTransformStep[] serverTransforms = [new("xor", "k"), new("base64", "")];
            var locations = new[] { ("cookie", "sid"), ("query", "q"), ("header", "X-Data"), ("body", "") };

            foreach ((string location, string name) in locations)
            {
                string? observedHost = null;
                string? observedUa = null;
                string? observedQueryParam = null;
                string? observedCookieHeader = null;
                string? observedHeader = null;

                var capturingHandler = new FakeHttpMessageHandler((req, _) =>
                {
                    observedHost = req.Headers.Host;
                    observedUa = req.Headers.TryGetValues("User-Agent", out var uas) ? string.Join("", uas) : null;
                    observedCookieHeader = req.Headers.TryGetValues("Cookie", out var cookies) ? string.Join("; ", cookies) : null;
                    observedHeader = req.Headers.TryGetValues("X-Data", out var hdrs) ? string.Join("", hdrs) : null;
                    observedQueryParam = req.RequestUri!.Query;

                    byte[] rawPayload = location switch
                    {
                        "cookie" => Encoding.UTF8.GetBytes(observedCookieHeader!.Split("sid=", 2)[1]),
                        "query" => Encoding.UTF8.GetBytes(Uri.UnescapeDataString(GetQueryValue(req.RequestUri, name))),
                        "header" => Encoding.UTF8.GetBytes(observedHeader!),
                        _ => req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult(),
                    };

                    byte[] unwrapped = HttpxTransforms.ReverseServerTransforms(rawPayload, clientTransforms);
                    string decrypted = crypto.Decrypt(Encoding.UTF8.GetString(unwrapped));
                    Assert.AreEqual("{\"ping\":1}", decrypted);

                    byte[] serverBody = HttpxTransforms.ApplyClientTransforms(
                        Encoding.UTF8.GetBytes(crypto.Encrypt("{\"pong\":true}")),
                        serverTransforms);

                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(serverBody),
                    });
                });

                var profileConfig = new HttpxProfileConfig
                {
                    CallbackDomains = ["https://front.example:443"],
                    PostVariation = new HttpxVariationConfig
                    {
                        Verb = "POST",
                        Uris = ["/api/v1"],
                        ClientHeaders =
                        [
                            new KeyValuePair<string, string>("User-Agent", "BaseUA/1.0"),
                            new KeyValuePair<string, string>("Host", "base.example"),
                            new KeyValuePair<string, string>("Cookie", "theme=dark"),
                        ],
                        ClientParameters = [new KeyValuePair<string, string>("v", "2")],
                        DomainSpecificHeaders =
                        [
                            new HttpxDomainHeaders
                            {
                                Domain = "https://front.example:443",
                                Headers =
                                [
                                    new KeyValuePair<string, string>("User-Agent", "OverrideUA/2.0"),
                                    new KeyValuePair<string, string>("Host", "override.example"),
                                ],
                            },
                        ],
                        MessageLocation = location,
                        MessageName = name,
                        ClientTransforms = clientTransforms,
                        ServerTransforms = serverTransforms,
                    },
                };

                var profile = new HttpxProfile(config, crypto, logger, mm, profileConfig, capturingHandler);

                // Act
                string reply = await profile.SendAsync("{\"ping\":1}", isPollOnly: false);

                // Assert
                Assert.AreEqual("{\"pong\":true}", reply, $"Failed round-trip for location '{location}'.");
                Assert.AreEqual("override.example", observedHost);
                Assert.AreEqual("OverrideUA/2.0", observedUa);
                StringAssert.Contains(observedQueryParam!, "v=2");
                if (location == "cookie")
                {
                    StringAssert.StartsWith(observedCookieHeader!, "theme=dark; sid=tok:");
                }
            }
        }

        [TestMethod]
        public async Task StartBeacon_UsesGetForPollPostForResponsesAndFailsOverAtThreshold()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var seenHosts = new List<string>();
            var seenMethods = new List<HttpMethod>();
            int call = 0;

            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                call++;
                seenHosts.Add(req.RequestUri!.Host);
                seenMethods.Add(req.Method);

                // First 2 requests fail to trigger failover_threshold = 2 onto second domain.
                if (call <= 2)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                }

                if (call == 3)
                {
                    string checkinJson = JsonSerializer.Serialize(new CheckinResponse
                    {
                        status = "success",
                        action = "checkin",
                        id = config.uuid!,
                    });
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(crypto.Encrypt(checkinJson), Encoding.UTF8, "text/plain"),
                    });
                }

                string taskingJson = JsonSerializer.Serialize(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = [new ServerTask { id = "hx-1", command = "pwd", parameters = "{}" }],
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(crypto.Encrypt(taskingJson), Encoding.UTF8, "text/plain"),
                });
            });

            var profileConfig = new HttpxProfileConfig
            {
                CallbackDomains = ["https://primary.invalid", "https://backup.invalid"],
                DomainRotation = "fail-over",
                FailoverThreshold = 2,
                GetVariation = new HttpxVariationConfig
                {
                    Verb = "GET",
                    Uris = ["/poll"],
                    MessageLocation = "header",
                    MessageName = "X-Poll",
                },
                PostVariation = new HttpxVariationConfig
                {
                    Verb = "POST",
                    Uris = ["/push"],
                    MessageLocation = "body",
                },
            };

            var profile = new HttpxProfile(config, crypto, logger, mm, profileConfig, handler, maxAttempts: 5, retryDelayMs: 1, randomNext: _ => 0);

            // Act 1 — Checkin uses POST
            CheckinResponse failCheckin = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

            // Assert 1 — 3 attempts: 2 on primary, then failover to backup on attempt 3
            Assert.AreEqual("success", failCheckin.status);
            CollectionAssert.AreEqual(new[] { "primary.invalid", "primary.invalid", "backup.invalid" }, seenHosts);
            Assert.IsTrue(seenMethods.All(m => m == HttpMethod.Post));

            // Act 1b — Oversized (>2000B) non-body poll upgrades GET to POST
            await profile.SendAsync(new string('A', 2200), isPollOnly: true);
            Assert.AreEqual(HttpMethod.Post, seenMethods[^1]);

            // Act 2 — Pure poll beacon tick uses GET
            GetTaskingResponse? received = null;
            profile.SetTaskingReceived += (_, args) =>
            {
                received = args.tasking_response;
                profile.StopBeacon();
            };

            await profile.StartBeacon().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert 2
            Assert.AreEqual(HttpMethod.Get, seenMethods[^1]);
            Assert.IsNotNull(received);
            Assert.AreEqual("hx-1", received.tasks[0].id);
        }

        [TestMethod]
        public async Task DomainRotation_RoundRobinAndRandom_SelectExpectedDomains()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            var rrHosts = new List<string>();
            var rrHandler = new FakeHttpMessageHandler((req, _) =>
            {
                rrHosts.Add(req.RequestUri!.Host);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(crypto.Encrypt("{\"ok\":true}")),
                });
            });

            var rrProfile = new HttpxProfile(
                config,
                crypto,
                logger,
                mm,
                new HttpxProfileConfig
                {
                    CallbackDomains = ["https://a.invalid", "https://b.invalid"],
                    DomainRotation = "round-robin",
                    GetVariation = new HttpxVariationConfig { Verb = "GET", Uris = ["/p"], MessageLocation = "query", MessageName = "q" },
                },
                rrHandler,
                randomNext: _ => 0);

            // Act
            await rrProfile.SendAsync("{}", isPollOnly: true);
            await rrProfile.SendAsync("{}", isPollOnly: true);
            await rrProfile.SendAsync("{}", isPollOnly: true);

            // Assert
            CollectionAssert.AreEqual(new[] { "a.invalid", "b.invalid", "a.invalid" }, rrHosts);

            var randHosts = new List<string>();
            var randHandler = new FakeHttpMessageHandler((req, _) =>
            {
                randHosts.Add(req.RequestUri!.Host);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(crypto.Encrypt("{\"ok\":true}")),
                });
            });
            var randProfile = new HttpxProfile(
                config,
                crypto,
                logger,
                mm,
                new HttpxProfileConfig
                {
                    CallbackDomains = ["https://a.invalid", "https://b.invalid"],
                    DomainRotation = "random",
                    GetVariation = new HttpxVariationConfig { Verb = "GET", Uris = ["/p"], MessageLocation = "query", MessageName = "q" },
                },
                randHandler,
                randomNext: max => Math.Min(1, max - 1));

            await randProfile.SendAsync("{}", isPollOnly: true);
            CollectionAssert.AreEqual(new[] { "b.invalid" }, randHosts);
        }

        private static string GetQueryValue(Uri uri, string key)
        {
            string query = uri.Query.TrimStart('?');
            foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = part.Split('=', 2);
                if (kv.Length == 2 && kv[0] == key)
                {
                    return kv[1];
                }
            }

            return string.Empty;
        }
    }
}
