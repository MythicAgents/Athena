using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Agent.Managers;
using Agent.Utilities;
using H.Pipes;
using http_server;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class NetworkAndHttpPluginTests
    {
        private static ServerJob MakeJob(string command, object parameters, string taskId = "net-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private sealed class FakeHttpRequestHandler : HttpMessageHandler
        {
            public List<(HttpMethod Method, Uri? Uri, string? Host, string? CustomHeader, string? Cookie, string? Body)> Requests { get; } = new();
            public string ResponseBody { get; set; } = "mocked-http-request-body";

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string? customHeader = request.Headers.TryGetValues("X-Test", out var vals) ? string.Join(",", vals) : null;
                string? cookie = request.Headers.TryGetValues("Cookie", out var cVals) ? string.Join("; ", cVals) : null;
                string? body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
                Requests.Add((request.Method, request.RequestUri, request.Headers.Host, customHeader, cookie, body));

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ResponseBody)
                };
            }
        }

        [TestMethod]
        public async Task HttpRequestPlugin_MockedHttpHandler_SendsGetWithHeadersCookiesHostAndPostWithBody()
        {
            // Arrange
            var mm = new TestMessageManager();
            using var handler = new FakeHttpRequestHandler { ResponseBody = "hello-mocked-http-request" };
            var httpRequestAssembly = System.Reflection.Assembly.Load("http-request, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            Type httpRequestType = httpRequestAssembly.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            var httpRequest = (IPlugin)Activator.CreateInstance(
                httpRequestType,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                binder: null,
                args: new object[] { mm, handler },
                culture: null)!;

            // Act — GET with custom header, Host override, and cookies
            using var getJob = MakeJob("http-request", new Dictionary<string, string>
            {
                ["url"] = "https://target.invalid/resource",
                ["method"] = "get",
                ["headers"] = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["X-Test"] = "athena-val",
                    ["Host"] = "override.invalid",
                }),
                ["cookies"] = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["session"] = "abc123",
                    ["role"] = "user",
                }),
            }, taskId: "http-req-get");
            await httpRequest.Execute(getJob);

            TaskResponse? getResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Act — POST with body
            handler.ResponseBody = "{\"ok\":true}";
            using var postJob = MakeJob("http-request", new Dictionary<string, string>
            {
                ["url"] = "https://target.invalid/submit",
                ["method"] = "post",
                ["body"] = "exfil-payload-body",
            }, taskId: "http-req-post");
            await httpRequest.Execute(postJob);

            TaskResponse? postResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(getResp);
            Assert.IsTrue(getResp.completed);
            using (JsonDocument getDoc = JsonDocument.Parse(getResp.user_output))
            {
                Assert.AreEqual("https://target.invalid/resource", getDoc.RootElement.GetProperty("url").GetString());
                Assert.AreEqual("GET", getDoc.RootElement.GetProperty("method").GetString());
                Assert.AreEqual(200, getDoc.RootElement.GetProperty("status_code").GetInt32());
                Assert.AreEqual("hello-mocked-http-request", getDoc.RootElement.GetProperty("body").GetString());
            }

            Assert.IsNotNull(postResp);
            Assert.IsTrue(postResp.completed);
            using (JsonDocument postDoc = JsonDocument.Parse(postResp.user_output))
            {
                Assert.AreEqual("https://target.invalid/submit", postDoc.RootElement.GetProperty("url").GetString());
                Assert.AreEqual("POST", postDoc.RootElement.GetProperty("method").GetString());
                Assert.AreEqual(200, postDoc.RootElement.GetProperty("status_code").GetInt32());
                Assert.AreEqual("{\"ok\":true}", postDoc.RootElement.GetProperty("body").GetString());
            }

            Assert.AreEqual(2, handler.Requests.Count);
            Assert.AreEqual(HttpMethod.Get, handler.Requests[0].Method);
            Assert.AreEqual("https://target.invalid/resource", handler.Requests[0].Uri!.ToString());
            Assert.AreEqual("override.invalid", handler.Requests[0].Host);
            Assert.AreEqual("athena-val", handler.Requests[0].CustomHeader);
            StringAssert.Contains(handler.Requests[0].Cookie, "session=abc123");
            StringAssert.Contains(handler.Requests[0].Cookie, "role=user");

            Assert.AreEqual(HttpMethod.Post, handler.Requests[1].Method);
            Assert.AreEqual("exfil-payload-body", handler.Requests[1].Body);
        }

        [TestMethod]
        public async Task HttpRequestPlugin_InvalidUrlAndInvalidHeadersJson_ReturnsErrorResponse()
        {
            // Arrange
            var httpRequestMm = new TestMessageManager();
            IPlugin? httpRequest = new PluginLoader(httpRequestMm).LoadPluginFromDisk("http-request");
            Assert.IsNotNull(httpRequest, "Failed to load http-request plugin.");

            // Invalid URI format
            using var badUriJob = MakeJob("http-request", new Dictionary<string, string>
            {
                ["url"] = "not a valid uri ://",
            }, taskId: "http-req-bad-uri");
            await httpRequest.Execute(badUriJob);
            TaskResponse? uriResp = JsonSerializer.Deserialize<TaskResponse>(httpRequestMm.GetRecentOutput());
            Assert.IsNotNull(uriResp);
            Assert.AreEqual("error", uriResp.status);
            Assert.IsTrue(uriResp.completed);
            using (JsonDocument uriErr = JsonDocument.Parse(uriResp.user_output))
            {
                Assert.AreEqual("http_request_error", uriErr.RootElement.GetProperty("code").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(uriErr.RootElement.GetProperty("error").GetString()));
            }

            // Invalid headers JSON
            using var badHeadersJob = MakeJob("http-request", new Dictionary<string, string>
            {
                ["url"] = "http://localhost/test",
                ["headers"] = "{not-valid-json",
            }, taskId: "http-req-bad-hdr");
            await httpRequest.Execute(badHeadersJob);
            TaskResponse? hdrResp = JsonSerializer.Deserialize<TaskResponse>(httpRequestMm.GetRecentOutput());
            Assert.IsNotNull(hdrResp);
            Assert.AreEqual("error", hdrResp.status);
            Assert.IsTrue(hdrResp.completed);
            using (JsonDocument hdrErr = JsonDocument.Parse(hdrResp.user_output))
            {
                Assert.AreEqual("http_request_error", hdrErr.RootElement.GetProperty("code").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(hdrErr.RootElement.GetProperty("error").GetString()));
            }
        }

        [TestMethod]
        public async Task HttpServerPlugin_HostAndListFiles_RegistersAndListsHostedEntries()
        {
            // Arrange
            var serverMm = new TestMessageManager();
            IPlugin? httpServer = new PluginLoader(serverMm).LoadPluginFromDisk("http-server");
            Assert.IsNotNull(httpServer, "Failed to load http-server plugin.");

            // Act — host two files and list them
            using var host1 = MakeJob("http-server", new Dictionary<string, object>
            {
                ["action"] = "host",
                ["fileName"] = "alpha.bin",
                ["fileContents"] = Misc.Base64Encode("data-1"),
            }, taskId: "h1");
            await httpServer.Execute(host1);
            TaskResponse? hostResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
            Assert.IsNotNull(hostResp);
            Assert.IsTrue(hostResp.completed);
            using (JsonDocument hostDoc = JsonDocument.Parse(hostResp.user_output))
            {
                Assert.AreEqual("host", hostDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual("alpha.bin", hostDoc.RootElement.GetProperty("file_name").GetString());
                Assert.AreEqual("/alpha.bin", hostDoc.RootElement.GetProperty("path").GetString());
                Assert.AreEqual(6, hostDoc.RootElement.GetProperty("size").GetInt32());
                Assert.IsTrue(hostDoc.RootElement.GetProperty("hosted").GetBoolean());
            }

            using var host2 = MakeJob("http-server", new Dictionary<string, object>
            {
                ["action"] = "host",
                ["fileName"] = "beta.txt",
                ["fileContents"] = Misc.Base64Encode("data-2"),
            }, taskId: "h2");
            await httpServer.Execute(host2);

            using var listJob = MakeJob("http-server", new Dictionary<string, object> { ["action"] = "list" }, taskId: "h3");
            await httpServer.Execute(listJob);
            TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(listResp);
            Assert.IsTrue(listResp.completed);
            using (JsonDocument listDoc = JsonDocument.Parse(listResp.user_output))
            {
                Assert.AreEqual(JsonValueKind.Array, listDoc.RootElement.ValueKind);
                List<string> fileNames = listDoc.RootElement.EnumerateArray()
                    .Select(e => e.GetProperty("file_name").GetString()!)
                    .ToList();
                CollectionAssert.Contains(fileNames, "alpha.bin");
                CollectionAssert.Contains(fileNames, "beta.txt");
            }
        }

        [TestMethod]
        public async Task HttpServerAndHttpRequest_InvalidParameters_ReturnErrorResponses()
        {
            // Arrange
            var serverMm = new TestMessageManager();
            var httpRequestMm = new TestMessageManager();
            IPlugin? httpServer = new PluginLoader(serverMm).LoadPluginFromDisk("http-server");
            IPlugin? httpRequest = new PluginLoader(httpRequestMm).LoadPluginFromDisk("http-request");
            Assert.IsNotNull(httpServer);
            Assert.IsNotNull(httpRequest);

            // http-server stop when not running
            using var stopJob = MakeJob("http-server", new Dictionary<string, object> { ["action"] = "stop" }, taskId: "s1");
            await httpServer.Execute(stopJob);
            TaskResponse? stopResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
            Assert.IsNotNull(stopResp);
            Assert.AreEqual("error", stopResp.status);
            using (JsonDocument stopErr = JsonDocument.Parse(stopResp.user_output))
            {
                Assert.AreEqual("server_not_running", stopErr.RootElement.GetProperty("code").GetString());
            }

            // http-server invalid action
            using var badActionJob = MakeJob("http-server", new Dictionary<string, object> { ["action"] = "bogus" }, taskId: "s2");
            await httpServer.Execute(badActionJob);
            TaskResponse? badActionResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
            Assert.IsNotNull(badActionResp);
            Assert.AreEqual("error", badActionResp.status);
            using (JsonDocument badErr = JsonDocument.Parse(badActionResp.user_output))
            {
                Assert.AreEqual("invalid_parameters", badErr.RootElement.GetProperty("code").GetString());
            }

            // http-request missing URL
            using var noUrlJob = MakeJob("http-request", new Dictionary<string, string>(), taskId: "w1");
            await httpRequest.Execute(noUrlJob);
            TaskResponse? noUrlResp = JsonSerializer.Deserialize<TaskResponse>(httpRequestMm.GetRecentOutput());
            Assert.IsNotNull(noUrlResp);
            Assert.AreEqual("error", noUrlResp.status);
            using (JsonDocument noUrlErr = JsonDocument.Parse(noUrlResp.user_output))
            {
                Assert.AreEqual("missing_url", noUrlErr.RootElement.GetProperty("code").GetString());
                Assert.AreEqual("A URL needs to be specified.", noUrlErr.RootElement.GetProperty("error").GetString());
            }
        }

        private sealed class FakeHttpServerListener : IHttpServerListener
        {
            private readonly TaskCompletionSource<HttpListenerContext> _contextTcs =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool IsListening { get; private set; }
            public List<string> Prefixes { get; } = new();
            public bool Disposed { get; private set; }

            public void AddPrefix(string uriPrefix) => Prefixes.Add(uriPrefix);

            public void Start() => IsListening = true;

            public void Stop()
            {
                IsListening = false;
                _contextTcs.TrySetException(new HttpListenerException(995, "Listener stopped"));
            }

            public void FailListener(Exception ex)
            {
                IsListening = false;
                _contextTcs.TrySetException(ex);
            }

            public Task<HttpListenerContext> GetContextAsync() => _contextTcs.Task;

            public void Dispose()
            {
                Disposed = true;
                Stop();
            }
        }

        private static IPlugin CreateMockedHttpServerPlugin(TestMessageManager mm, Func<IHttpServerListener> listenerFactory)
        {
            Type httpServerType = typeof(IHttpServerListener).Assembly
                .GetTypes()
                .Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            return (IPlugin)Activator.CreateInstance(
                httpServerType,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                binder: null,
                args: new object[] { mm, listenerFactory },
                culture: null)!;
        }

        [TestMethod]
        public async Task HttpServerPlugin_RejectsDuplicateStartWhileRunningAndStopsCleanly()
        {
            // Arrange
            const int port = 18080;
            var serverMm = new TestMessageManager();
            var listener = new FakeHttpServerListener();
            IPlugin httpServer = CreateMockedHttpServerPlugin(serverMm, () => listener);

            using var startJob = MakeJob("http-server", new Dictionary<string, object>
            {
                ["action"] = "start",
                ["port"] = port,
            }, taskId: "http-start-1");
            serverMm.AddJob(startJob);

            Task startTask = Task.Run(() => httpServer.Execute(startJob));
            try
            {
                // Wait for started event
                TaskResponse? firstResp = null;
                DateTime deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    if (serverMm.HasResponses())
                    {
                        firstResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
                        break;
                    }

                    await Task.Delay(15);
                }

                Assert.IsNotNull(firstResp, "http-server did not emit a startup response.");
                Assert.IsFalse(firstResp.completed);
                using (JsonDocument startedDoc = JsonDocument.Parse(firstResp.user_output.Trim()))
                {
                    Assert.AreEqual("started", startedDoc.RootElement.GetProperty("event").GetString());
                    Assert.AreEqual(port, startedDoc.RootElement.GetProperty("port").GetInt32());
                }
                CollectionAssert.Contains(listener.Prefixes, $"http://localhost:{port}/");

                // Act — duplicate start must be rejected with already_running
                using var dupStartJob = MakeJob("http-server", new Dictionary<string, object>
                {
                    ["action"] = "start",
                    ["port"] = port,
                }, taskId: "http-start-dup");
                await httpServer.Execute(dupStartJob);

                TaskResponse? dupResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
                Assert.IsNotNull(dupResp);
                Assert.AreEqual("error", dupResp.status);
                Assert.IsTrue(dupResp.completed);
                using (JsonDocument dupDoc = JsonDocument.Parse(dupResp.user_output))
                {
                    Assert.AreEqual("already_running", dupDoc.RootElement.GetProperty("code").GetString());
                }

                // Stop server cleanly
                using var stopJob = MakeJob("http-server", new Dictionary<string, object> { ["action"] = "stop" }, taskId: "http-stop-1");
                await httpServer.Execute(stopJob);
                await startTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.IsTrue(listener.Disposed, "Expected listener to be disposed on stop.");
                List<TaskResponse> startResps = serverMm.taskResponses
                    .Select(r => JsonSerializer.Deserialize<TaskResponse>(r)!)
                    .Where(r => r.task_id == "http-start-1")
                    .ToList();
                Assert.IsTrue(startResps.Any(r => r.completed), "Expected start task to complete after stop.");
                Assert.IsFalse(startResps.Any(r => r.status == "error"), "Expected clean stop without error status.");
            }
            finally
            {
                startJob.cancellationtokensource.Cancel();
                await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromSeconds(2)));
            }
        }

        [TestMethod]
        public async Task HttpServerPlugin_InvalidBase64AndFatalListenerFailure_ReturnErrorAndExitLoop()
        {
            // Arrange
            var serverMm = new TestMessageManager();
            var listener = new FakeHttpServerListener();
            IPlugin httpServer = CreateMockedHttpServerPlugin(serverMm, () => listener);

            // Invalid base64 fileContents must trigger invalid_file_contents
            using var badHostJob = MakeJob("http-server", new Dictionary<string, object>
            {
                ["action"] = "host",
                ["fileName"] = "broken.bin",
                ["fileContents"] = "!!!not-valid-base64!!!",
            }, taskId: "http-bad-b64");
            await httpServer.Execute(badHostJob);

            TaskResponse? badHostResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
            Assert.IsNotNull(badHostResp);
            Assert.AreEqual("error", badHostResp.status);
            Assert.IsTrue(badHostResp.completed);
            using (JsonDocument errDoc = JsonDocument.Parse(badHostResp.user_output))
            {
                Assert.AreEqual("invalid_file_contents", errDoc.RootElement.GetProperty("code").GetString());
            }

            // Fatal listener failure while running must break out of loop instead of spinning forever
            using var startJob = MakeJob("http-server", new Dictionary<string, object>
            {
                ["action"] = "start",
                ["port"] = 18081,
            }, taskId: "http-fatal-1");
            serverMm.AddJob(startJob);

            Task startTask = Task.Run(() => httpServer.Execute(startJob));
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && !listener.IsListening)
            {
                await Task.Delay(15);
            }

            Assert.IsTrue(listener.IsListening, "Expected fake listener to start.");
            listener.FailListener(new ObjectDisposedException("HttpListener"));
            await startTask.WaitAsync(TimeSpan.FromSeconds(5));

            List<TaskResponse> fatalResps = serverMm.taskResponses
                .Select(r => JsonSerializer.Deserialize<TaskResponse>(r)!)
                .Where(r => r.task_id == "http-fatal-1")
                .ToList();
            Assert.IsTrue(fatalResps.Any(r => r.completed), "Expected start task to complete after fatal listener failure.");
        }

        [TestMethod]
        public async Task TestPortPlugin_DetectsOpenPortInvalidPortAndValidatesMissingInputs()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("test-port");
            Assert.IsNotNull(plugin, "Failed to load test-port plugin.");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int openPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            try
            {
                using var scanJob = MakeJob("test-port", new Dictionary<string, string>
                {
                    ["hosts"] = "127.0.0.1",
                    ["ports"] = $"{openPort},99999",
                }, taskId: "tp-1");

                // Act
                await plugin.Execute(scanJob);
                List<string> responses = mm.GetTaskResponses();

                // Assert
                Assert.AreEqual(1, responses.Count);
                TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
                Assert.IsNotNull(parsed);
                Assert.IsTrue(parsed.completed);

                string[] lines = parsed.user_output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.AreEqual(2, lines.Length);

                var records = lines.Select(line => JsonDocument.Parse(line)).ToList();
                try
                {
                    JsonElement openRec = records.Single(d => d.RootElement.GetProperty("port").GetInt32() == openPort).RootElement;
                    Assert.AreEqual("127.0.0.1", openRec.GetProperty("host").GetString());
                    Assert.IsTrue(openRec.GetProperty("open").GetBoolean());
                    Assert.AreEqual(JsonValueKind.Null, openRec.GetProperty("error").ValueKind);

                    JsonElement invalidRec = records.Single(d => d.RootElement.GetProperty("port").GetInt32() == 99999).RootElement;
                    Assert.AreEqual("127.0.0.1", invalidRec.GetProperty("host").GetString());
                    Assert.IsFalse(invalidRec.GetProperty("open").GetBoolean());
                    StringAssert.Contains(invalidRec.GetProperty("error").GetString(), "Invalid port");
                }
                finally
                {
                    foreach (JsonDocument d in records)
                    {
                        d.Dispose();
                    }
                }
            }
            finally
            {
                listener.Stop();
            }

            // Missing targets
            using var noTargetsJob = MakeJob("test-port", new Dictionary<string, string> { ["ports"] = "80" }, taskId: "tp-2");
            await plugin.Execute(noTargetsJob);
            TaskResponse? noTargets = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
            Assert.IsNotNull(noTargets);
            Assert.AreEqual("error", noTargets.status);
            using (JsonDocument err = JsonDocument.Parse(noTargets.user_output))
            {
                Assert.AreEqual("missing_targets", err.RootElement.GetProperty("code").GetString());
                StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "No targets provided!");
            }

            // Missing ports
            using var noPortsJob = MakeJob("test-port", new Dictionary<string, string> { ["hosts"] = "127.0.0.1" }, taskId: "tp-3");
            await plugin.Execute(noPortsJob);
            TaskResponse? noPorts = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
            Assert.IsNotNull(noPorts);
            Assert.AreEqual("error", noPorts.status);
            using (JsonDocument err = JsonDocument.Parse(noPorts.user_output))
            {
                Assert.AreEqual("missing_ports", err.RootElement.GetProperty("code").GetString());
                StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "No ports provided!");
            }
        }

        [TestMethod]
        public async Task NsLookupPlugin_ResolvesLocalhostAndReportsNotFoundForInvalidDomain()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("nslookup");
            Assert.IsNotNull(plugin, "Failed to load nslookup plugin.");

            using var lookupJob = MakeJob("nslookup", new Dictionary<string, string>
            {
                ["hosts"] = "localhost,nonexistent.invalid",
            }, taskId: "ns-1");

            // Act
            await plugin.Execute(lookupJob);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using (JsonDocument doc = JsonDocument.Parse(response.user_output))
            {
                Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
                Assert.AreEqual(2, doc.RootElement.GetArrayLength());

                JsonElement localhost = doc.RootElement[0];
                Assert.AreEqual("localhost", localhost.GetProperty("query").GetString());
                Assert.AreEqual("forward", localhost.GetProperty("lookup_type").GetString());
                Assert.IsTrue(localhost.GetProperty("found").GetBoolean());
                Assert.IsTrue(localhost.GetProperty("addresses").GetArrayLength() > 0);

                JsonElement missing = doc.RootElement[1];
                Assert.AreEqual("nonexistent.invalid", missing.GetProperty("query").GetString());
                Assert.AreEqual("forward", missing.GetProperty("lookup_type").GetString());
                Assert.IsFalse(missing.GetProperty("found").GetBoolean());
                Assert.AreEqual(0, missing.GetProperty("addresses").GetArrayLength());
                Assert.IsFalse(string.IsNullOrWhiteSpace(missing.GetProperty("error").GetString()));
            }

            // Invalid JSON
            using var badJob = new ServerJob(new ServerTask { id = "ns-2", command = "nslookup", parameters = "{bad" });
            await plugin.Execute(badJob);
            TaskResponse? errResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(errResp);
            Assert.AreEqual("error", errResp.status);
            using (JsonDocument errDoc = JsonDocument.Parse(errResp.user_output))
            {
                Assert.AreEqual("invalid_parameters", errDoc.RootElement.GetProperty("code").GetString());
            }
        }

        [TestMethod]
        public async Task ArpScanPlugin_RejectsInvalidCidrAndInvalidTimeout()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("arp-scan");
            Assert.IsNotNull(plugin, "Failed to load arp-scan plugin.");

            using var badCidr = MakeJob("arp-scan", new Dictionary<string, string> { ["cidr"] = "not-a-cidr" }, taskId: "arp-1");
            await plugin.Execute(badCidr);
            TaskResponse? cidrResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(cidrResp);
            Assert.AreEqual("error", cidrResp.status);
            using (JsonDocument cidrErr = JsonDocument.Parse(cidrResp.user_output))
            {
                Assert.AreEqual("invalid_cidr", cidrErr.RootElement.GetProperty("code").GetString());
                Assert.AreEqual("Invalid or missing CIDR parameter.", cidrErr.RootElement.GetProperty("error").GetString());
            }

            using var badTimeout = MakeJob("arp-scan", new Dictionary<string, string> { ["cidr"] = "127.0.0.1/32", ["timeout"] = "abc" }, taskId: "arp-2");
            await plugin.Execute(badTimeout);
            TaskResponse? timeoutResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(timeoutResp);
            Assert.AreEqual("error", timeoutResp.status);
            using (JsonDocument timeoutErr = JsonDocument.Parse(timeoutResp.user_output))
            {
                Assert.AreEqual("invalid_timeout", timeoutErr.RootElement.GetProperty("code").GetString());
                Assert.AreEqual("Invalid timeout parameter.", timeoutErr.RootElement.GetProperty("error").GetString());
            }
        }

        [TestMethod]
        public async Task P2pSmbPlugin_ListUnlinkValidationAndUnknownDelegate_BehaveSafely()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("p2p-smb");
            Assert.IsNotNull(loaded, "Failed to load p2p-smb plugin.");
            Assert.AreEqual("p2p-smb", loaded.Name);
            var forwarder = (IForwarderPlugin)loaded;

            // list returns empty JSON array
            using var listJob = MakeJob("p2p-smb", new Dictionary<string, string> { ["action"] = "list" }, taskId: "smb-1");
            await forwarder.Execute(listJob);
            TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(listResp);
            Assert.IsTrue(listResp.completed);
            Assert.AreEqual("[]", listResp.user_output);

            // unlink nonexistent id
            using var unlinkJob = MakeJob("p2p-smb", new Dictionary<string, string> { ["action"] = "unlink", ["link_id"] = "missing" }, taskId: "smb-2");
            await forwarder.Execute(unlinkJob);
            TaskResponse? unlinkResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unlinkResp);
            Assert.AreEqual("error", unlinkResp.status);
            using (JsonDocument unlinkErr = JsonDocument.Parse(unlinkResp.user_output))
            {
                Assert.AreEqual("smb_unlink_error", unlinkErr.RootElement.GetProperty("code").GetString());
                Assert.AreEqual("Failed to unlink.", unlinkErr.RootElement.GetProperty("error").GetString());
            }

            // malformed JSON
            using var badJob = new ServerJob(new ServerTask { id = "smb-3", command = "p2p-smb", parameters = "{bad" });
            await forwarder.Execute(badJob);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);
            using (JsonDocument badErr = JsonDocument.Parse(badResp.user_output))
            {
                Assert.AreEqual("invalid_parameters", badErr.RootElement.GetProperty("code").GetString());
            }

            // ForwardDelegate with unknown UUID does not throw
            await forwarder.ForwardDelegate(new DelegateMessage { uuid = "unknown", message = "abc", c2_profile = "smb" });
        }

        [TestMethod]
        public async Task P2pSmbPlugin_LinkForwardAndUnlink_EmitsRemoveEdgeDisconnectsAndAllowsRelink()
        {
            // Arrange
            string pipeName = $"athena-smb-test-{Guid.NewGuid():N}";
            string parentUuid = Guid.NewGuid().ToString();
            string initialChildUuid = Guid.NewGuid().ToString();
            string callbackChildUuid = Guid.NewGuid().ToString();
            string activeChildUuid = initialChildUuid;

            var disconnectedSignal = new SemaphoreSlim(0);
            var serverReceivedChunk = new SemaphoreSlim(0);
            await using var server = new PipeServer<SmbMessage>(pipeName);
            server.ClientConnected += async (_, _) =>
            {
                await server.WriteAsync(new SmbMessage
                {
                    guid = Guid.NewGuid().ToString(),
                    message_type = "success",
                    delegate_message = string.Empty,
                    agent_guid = activeChildUuid,
                    final = true,
                });
            };
            server.ClientDisconnected += (_, _) => disconnectedSignal.Release();
            server.MessageReceived += async (_, args) =>
            {
                if (args.Message is null || args.Message.message_type == "success")
                {
                    return;
                }

                serverReceivedChunk.Release();
                await server.WriteAsync(new SmbMessage
                {
                    guid = Guid.NewGuid().ToString(),
                    message_type = "success",
                    delegate_message = string.Empty,
                    agent_guid = activeChildUuid,
                    final = true,
                });
            };
            await server.StartAsync();

            var mm = new TestMessageManager();
            var cfg = new TestAgentConfig { uuid = parentUuid };
            IPlugin? loaded = new PluginLoader(mm, cfg).LoadPluginFromDisk("p2p-smb");
            Assert.IsNotNull(loaded, "Failed to load p2p-smb plugin.");
            var forwarder = (IForwarderPlugin)loaded;

            // Act 1 — Link
            using var linkJob = MakeJob("p2p-smb", new Dictionary<string, string>
            {
                ["action"] = "link",
                ["hostname"] = ".",
                ["pipename"] = pipeName,
            }, taskId: "smb-link-1");
            await forwarder.Execute(linkJob);

            EdgeResponse? linkResp = JsonSerializer.Deserialize<EdgeResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(linkResp);
            Assert.IsTrue(linkResp.completed);
            Assert.AreEqual(1, linkResp.edges.Count);
            Assert.AreEqual("add", linkResp.edges[0].action);
            Assert.AreEqual(parentUuid, linkResp.edges[0].source);
            Assert.AreEqual(initialChildUuid, linkResp.edges[0].destination);
            Assert.AreEqual("smb", linkResp.edges[0].c2_profile);
            using (JsonDocument linkDoc = JsonDocument.Parse(linkResp.user_output))
            {
                Assert.AreEqual("link", linkDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual(".", linkDoc.RootElement.GetProperty("hostname").GetString());
                Assert.AreEqual(pipeName, linkDoc.RootElement.GetProperty("pipename").GetString());
                Assert.AreEqual(initialChildUuid, linkDoc.RootElement.GetProperty("linked_agent_id").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(linkDoc.RootElement.GetProperty("link_id").GetString()));
                Assert.IsTrue(linkDoc.RootElement.GetProperty("success").GetBoolean());
            }

            // Act 2 — Simulate checkin UUID swap from Mythic via ForwardDelegate
            activeChildUuid = callbackChildUuid;
            await forwarder.ForwardDelegate(new DelegateMessage
            {
                uuid = initialChildUuid,
                new_uuid = callbackChildUuid,
                c2_profile = "smb",
                message = "checkin-reply-payload",
            });
            Assert.IsTrue(await serverReceivedChunk.WaitAsync(TimeSpan.FromSeconds(5)), "Child pipe server did not receive forwarded delegate message.");

            // Act 3 — Mismatched explicit filter must NOT unlink the single active connection
            using var wrongUnlinkJob = MakeJob("p2p-smb", new Dictionary<string, string>
            {
                ["action"] = "unlink",
                ["hostname"] = "wrong-host",
            }, taskId: "smb-unlink-wrong");
            await forwarder.Execute(wrongUnlinkJob);

            TaskResponse? wrongUnlinkResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(wrongUnlinkResp);
            Assert.AreEqual("error", wrongUnlinkResp.status);
            using (JsonDocument wrongErr = JsonDocument.Parse(wrongUnlinkResp.user_output))
            {
                Assert.AreEqual("smb_unlink_error", wrongErr.RootElement.GetProperty("code").GetString());
                Assert.AreEqual("Failed to unlink.", wrongErr.RootElement.GetProperty("error").GetString());
            }

            // Act 4 — Unlink using the pre-checkin UUID shown in `p2p-smb link` output
            using var unlinkJob = MakeJob("p2p-smb", new Dictionary<string, string>
            {
                ["action"] = "unlink",
                ["hostname"] = initialChildUuid,
            }, taskId: "smb-unlink-1");
            await forwarder.Execute(unlinkJob);

            EdgeResponse? unlinkResp = JsonSerializer.Deserialize<EdgeResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unlinkResp);
            Assert.IsTrue(unlinkResp.completed);
            Assert.AreEqual(string.Empty, unlinkResp.status);
            using (JsonDocument unlinkDoc = JsonDocument.Parse(unlinkResp.user_output))
            {
                Assert.AreEqual("unlink", unlinkDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual(".", unlinkDoc.RootElement.GetProperty("hostname").GetString());
                Assert.AreEqual(pipeName, unlinkDoc.RootElement.GetProperty("pipename").GetString());
                Assert.AreEqual(callbackChildUuid, unlinkDoc.RootElement.GetProperty("linked_agent_id").GetString());
                Assert.IsTrue(unlinkDoc.RootElement.GetProperty("success").GetBoolean());
            }
            Assert.IsNotNull(unlinkResp.edges);
            Assert.AreEqual(1, unlinkResp.edges.Count);
            Assert.AreEqual("remove", unlinkResp.edges[0].action);
            Assert.AreEqual(parentUuid, unlinkResp.edges[0].source);
            Assert.AreEqual(callbackChildUuid, unlinkResp.edges[0].destination);
            Assert.AreEqual("smb", unlinkResp.edges[0].c2_profile);

            Assert.IsTrue(await disconnectedSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Server did not observe client disconnect on unlink.");

            // Verify forwarder list is now empty
            using var listJob = MakeJob("p2p-smb", new Dictionary<string, string> { ["action"] = "list" }, taskId: "smb-list-after");
            await forwarder.Execute(listJob);
            TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(listResp);
            Assert.AreEqual("[]", listResp.user_output);

            // Act 5 — Relink to the same pipe and unlink by callback UUID via link_id
            using var relinkJob = MakeJob("p2p-smb", new Dictionary<string, string>
            {
                ["action"] = "link",
                ["hostname"] = ".",
                ["pipename"] = pipeName,
            }, taskId: "smb-relink-1");
            await forwarder.Execute(relinkJob);

            EdgeResponse? relinkResp = JsonSerializer.Deserialize<EdgeResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(relinkResp);
            Assert.AreEqual(1, relinkResp.edges.Count);
            Assert.AreEqual("add", relinkResp.edges[0].action);
            Assert.AreEqual(callbackChildUuid, relinkResp.edges[0].destination);
            using (JsonDocument relinkDoc = JsonDocument.Parse(relinkResp.user_output))
            {
                Assert.AreEqual("link", relinkDoc.RootElement.GetProperty("action").GetString());
                Assert.IsTrue(relinkDoc.RootElement.GetProperty("success").GetBoolean());
            }

            using var unlinkByIdJob = MakeJob("p2p-smb", new Dictionary<string, string>
            {
                ["action"] = "unlink",
                ["link_id"] = callbackChildUuid,
            }, taskId: "smb-unlink-2");
            await forwarder.Execute(unlinkByIdJob);

            EdgeResponse? unlinkByIdResp = JsonSerializer.Deserialize<EdgeResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unlinkByIdResp);
            Assert.AreEqual(string.Empty, unlinkByIdResp.status);
            Assert.AreEqual(1, unlinkByIdResp.edges.Count);
            Assert.AreEqual("remove", unlinkByIdResp.edges[0].action);
            Assert.AreEqual(callbackChildUuid, unlinkByIdResp.edges[0].destination);
            using (JsonDocument unlinkByIdDoc = JsonDocument.Parse(unlinkByIdResp.user_output))
            {
                Assert.AreEqual("unlink", unlinkByIdDoc.RootElement.GetProperty("action").GetString());
                Assert.IsTrue(unlinkByIdDoc.RootElement.GetProperty("success").GetBoolean());
            }
            Assert.IsTrue(await disconnectedSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Server did not observe second disconnect on unlink.");
        }
    }
}
