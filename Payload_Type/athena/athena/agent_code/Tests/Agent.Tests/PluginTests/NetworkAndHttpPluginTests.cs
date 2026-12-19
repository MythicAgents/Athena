using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Agent.Managers;
using Agent.Utilities;
using H.Pipes;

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

        private sealed class FakeWgetHttpHandler : HttpMessageHandler
        {
            public List<(HttpMethod Method, Uri? Uri, string? Host, string? CustomHeader, string? Cookie, string? Body)> Requests { get; } = new();
            public string ResponseBody { get; set; } = "mocked-wget-body";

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
        public async Task WgetPlugin_MockedHttpHandler_SendsGetWithHeadersCookiesHostAndPostWithBody()
        {
            // Arrange
            var mm = new TestMessageManager();
            using var handler = new FakeWgetHttpHandler { ResponseBody = "hello-mocked-wget" };
            var wgetAssembly = System.Reflection.Assembly.Load("wget, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            Type wgetType = wgetAssembly.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            var wget = (IPlugin)Activator.CreateInstance(
                wgetType,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                binder: null,
                args: new object[] { mm, handler },
                culture: null)!;

            // Act — GET with custom header, Host override, and cookies
            using var getJob = MakeJob("wget", new Dictionary<string, string>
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
            }, taskId: "wget-get");
            await wget.Execute(getJob);

            TaskResponse? getResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Act — POST with body
            handler.ResponseBody = "{\"ok\":true}";
            using var postJob = MakeJob("wget", new Dictionary<string, string>
            {
                ["url"] = "https://target.invalid/submit",
                ["method"] = "post",
                ["body"] = "exfil-payload-body",
            }, taskId: "wget-post");
            await wget.Execute(postJob);

            TaskResponse? postResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(getResp);
            Assert.IsTrue(getResp.completed);
            Assert.AreEqual("hello-mocked-wget", getResp.user_output);

            Assert.IsNotNull(postResp);
            Assert.IsTrue(postResp.completed);
            Assert.AreEqual("{\"ok\":true}", postResp.user_output);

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
        public async Task WgetPlugin_InvalidUrlAndInvalidHeadersJson_ReturnsErrorResponse()
        {
            // Arrange
            var wgetMm = new TestMessageManager();
            IPlugin? wget = new PluginLoader(wgetMm).LoadPluginFromDisk("wget");
            Assert.IsNotNull(wget, "Failed to load wget plugin.");

            // Invalid URI format
            using var badUriJob = MakeJob("wget", new Dictionary<string, string>
            {
                ["url"] = "not a valid uri ://",
            }, taskId: "wget-bad-uri");
            await wget.Execute(badUriJob);
            TaskResponse? uriResp = JsonSerializer.Deserialize<TaskResponse>(wgetMm.GetRecentOutput());
            Assert.IsNotNull(uriResp);
            Assert.AreEqual("error", uriResp.status);
            Assert.IsTrue(uriResp.completed);

            // Invalid headers JSON
            using var badHeadersJob = MakeJob("wget", new Dictionary<string, string>
            {
                ["url"] = "http://localhost/test",
                ["headers"] = "{not-valid-json",
            }, taskId: "wget-bad-hdr");
            await wget.Execute(badHeadersJob);
            TaskResponse? hdrResp = JsonSerializer.Deserialize<TaskResponse>(wgetMm.GetRecentOutput());
            Assert.IsNotNull(hdrResp);
            Assert.AreEqual("error", hdrResp.status);
            Assert.IsTrue(hdrResp.completed);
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
            Assert.AreEqual("alpha.bin available at /alpha.bin", hostResp.user_output);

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
            StringAssert.Contains(listResp.user_output, "alpha.bin");
            StringAssert.Contains(listResp.user_output, "beta.txt");
        }

        [TestMethod]
        public async Task HttpServerAndWget_InvalidParameters_ReturnErrorResponses()
        {
            // Arrange
            var serverMm = new TestMessageManager();
            var wgetMm = new TestMessageManager();
            IPlugin? httpServer = new PluginLoader(serverMm).LoadPluginFromDisk("http-server");
            IPlugin? wget = new PluginLoader(wgetMm).LoadPluginFromDisk("wget");
            Assert.IsNotNull(httpServer);
            Assert.IsNotNull(wget);

            // http-server stop when not running
            using var stopJob = MakeJob("http-server", new Dictionary<string, object> { ["action"] = "stop" }, taskId: "s1");
            await httpServer.Execute(stopJob);
            TaskResponse? stopResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
            Assert.IsNotNull(stopResp);
            Assert.AreEqual("error", stopResp.status);

            // http-server invalid action
            using var badActionJob = MakeJob("http-server", new Dictionary<string, object> { ["action"] = "bogus" }, taskId: "s2");
            await httpServer.Execute(badActionJob);
            TaskResponse? badActionResp = JsonSerializer.Deserialize<TaskResponse>(serverMm.GetRecentOutput());
            Assert.IsNotNull(badActionResp);
            Assert.AreEqual("error", badActionResp.status);

            // wget missing URL
            using var noUrlJob = MakeJob("wget", new Dictionary<string, string>(), taskId: "w1");
            await wget.Execute(noUrlJob);
            TaskResponse? noUrlResp = JsonSerializer.Deserialize<TaskResponse>(wgetMm.GetRecentOutput());
            Assert.IsNotNull(noUrlResp);
            Assert.AreEqual("error", noUrlResp.status);
            Assert.AreEqual("A URL needs to be specified.", noUrlResp.user_output);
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
                StringAssert.Contains(parsed.user_output, $"{openPort} - Open");
                StringAssert.Contains(parsed.user_output, "99999 - Invalid port");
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
            StringAssert.Contains(noTargets.user_output, "No targets provided!");

            // Missing ports
            using var noPortsJob = MakeJob("test-port", new Dictionary<string, string> { ["hosts"] = "127.0.0.1" }, taskId: "tp-3");
            await plugin.Execute(noPortsJob);
            TaskResponse? noPorts = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
            Assert.IsNotNull(noPorts);
            Assert.AreEqual("error", noPorts.status);
            StringAssert.Contains(noPorts.user_output, "No ports provided!");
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
            StringAssert.Contains(response.user_output, "localhost");
            StringAssert.Contains(response.user_output, "nonexistent.invalid\t\tNOTFOUND");

            // Invalid JSON
            using var badJob = new ServerJob(new ServerTask { id = "ns-2", command = "nslookup", parameters = "{bad" });
            await plugin.Execute(badJob);
            TaskResponse? errResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(errResp);
            Assert.AreEqual("error", errResp.status);
        }

        [TestMethod]
        public async Task ArpPlugin_RejectsInvalidCidrAndInvalidTimeout()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("arp");
            Assert.IsNotNull(plugin, "Failed to load arp plugin.");

            using var badCidr = MakeJob("arp", new Dictionary<string, string> { ["cidr"] = "not-a-cidr" }, taskId: "arp-1");
            await plugin.Execute(badCidr);
            TaskResponse? cidrResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(cidrResp);
            Assert.AreEqual("error", cidrResp.status);
            Assert.AreEqual("Invalid or missing CIDR parameter.", cidrResp.user_output);

            using var badTimeout = MakeJob("arp", new Dictionary<string, string> { ["cidr"] = "127.0.0.1/32", ["timeout"] = "abc" }, taskId: "arp-2");
            await plugin.Execute(badTimeout);
            TaskResponse? timeoutResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(timeoutResp);
            Assert.AreEqual("error", timeoutResp.status);
            Assert.AreEqual("Invalid timeout parameter.", timeoutResp.user_output);
        }

        [TestMethod]
        public async Task SmbPlugin_ListUnlinkValidationAndUnknownDelegate_BehaveSafely()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("smb");
            Assert.IsNotNull(loaded, "Failed to load smb plugin.");
            var forwarder = (IForwarderPlugin)loaded;

            // list returns empty JSON dictionary
            using var listJob = MakeJob("smb", new Dictionary<string, string> { ["action"] = "list" }, taskId: "smb-1");
            await forwarder.Execute(listJob);
            TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(listResp);
            Assert.IsTrue(listResp.completed);
            Assert.AreEqual("{}", listResp.user_output);

            // unlink nonexistent id
            using var unlinkJob = MakeJob("smb", new Dictionary<string, string> { ["action"] = "unlink", ["link_id"] = "missing" }, taskId: "smb-2");
            await forwarder.Execute(unlinkJob);
            TaskResponse? unlinkResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unlinkResp);
            Assert.AreEqual("error", unlinkResp.status);
            Assert.AreEqual("Failed to unlink.", unlinkResp.user_output);

            // malformed JSON
            using var badJob = new ServerJob(new ServerTask { id = "smb-3", command = "smb", parameters = "{bad" });
            await forwarder.Execute(badJob);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);

            // ForwardDelegate with unknown UUID does not throw
            await forwarder.ForwardDelegate(new DelegateMessage { uuid = "unknown", message = "abc", c2_profile = "smb" });
        }

        [TestMethod]
        public async Task SmbPlugin_LinkForwardAndUnlink_EmitsRemoveEdgeDisconnectsAndAllowsRelink()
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
            IPlugin? loaded = new PluginLoader(mm, cfg).LoadPluginFromDisk("smb");
            Assert.IsNotNull(loaded, "Failed to load smb plugin.");
            var forwarder = (IForwarderPlugin)loaded;

            // Act 1 — Link
            using var linkJob = MakeJob("smb", new Dictionary<string, string>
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
            using var wrongUnlinkJob = MakeJob("smb", new Dictionary<string, string>
            {
                ["action"] = "unlink",
                ["hostname"] = "wrong-host",
            }, taskId: "smb-unlink-wrong");
            await forwarder.Execute(wrongUnlinkJob);

            TaskResponse? wrongUnlinkResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(wrongUnlinkResp);
            Assert.AreEqual("error", wrongUnlinkResp.status);
            Assert.AreEqual("Failed to unlink.", wrongUnlinkResp.user_output);

            // Act 4 — Unlink using the pre-checkin UUID shown in `smb link` output
            using var unlinkJob = MakeJob("smb", new Dictionary<string, string>
            {
                ["action"] = "unlink",
                ["hostname"] = initialChildUuid,
            }, taskId: "smb-unlink-1");
            await forwarder.Execute(unlinkJob);

            EdgeResponse? unlinkResp = JsonSerializer.Deserialize<EdgeResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unlinkResp);
            Assert.IsTrue(unlinkResp.completed);
            Assert.AreEqual(string.Empty, unlinkResp.status);
            StringAssert.Contains(unlinkResp.user_output, "Link removed.");
            Assert.IsNotNull(unlinkResp.edges);
            Assert.AreEqual(1, unlinkResp.edges.Count);
            Assert.AreEqual("remove", unlinkResp.edges[0].action);
            Assert.AreEqual(parentUuid, unlinkResp.edges[0].source);
            Assert.AreEqual(callbackChildUuid, unlinkResp.edges[0].destination);
            Assert.AreEqual("smb", unlinkResp.edges[0].c2_profile);

            Assert.IsTrue(await disconnectedSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Server did not observe client disconnect on unlink.");

            // Verify forwarder list is now empty
            using var listJob = MakeJob("smb", new Dictionary<string, string> { ["action"] = "list" }, taskId: "smb-list-after");
            await forwarder.Execute(listJob);
            TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(listResp);
            Assert.AreEqual("{}", listResp.user_output);

            // Act 5 — Relink to the same pipe and unlink by callback UUID via link_id
            using var relinkJob = MakeJob("smb", new Dictionary<string, string>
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

            using var unlinkByIdJob = MakeJob("smb", new Dictionary<string, string>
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
            Assert.IsTrue(await disconnectedSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Server did not observe second disconnect on unlink.");
        }
    }
}
