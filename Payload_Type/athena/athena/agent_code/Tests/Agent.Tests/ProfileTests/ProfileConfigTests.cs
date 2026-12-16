using System.Net;
using System.Text;
using Agent.Crypto;
using Agent.Managers;
using Agent.Profiles;
using Agent.Profiles.Websocket;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class ProfileConfigTests
    {
        private sealed class CapturingHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;
            public List<HttpRequestMessage> Requests { get; } = new();

            public CapturingHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return _responder(request);
            }
        }

        private static string FindAgentCodeRoot()
        {
            DirectoryInfo? current = new DirectoryInfo(AppContext.BaseDirectory);
            while (current is not null)
            {
                if (File.Exists(Path.Combine(current.FullName, "Agent.sln")))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }

            throw new DirectoryNotFoundException("Could not locate agent_code root containing Agent.sln.");
        }

        [TestMethod]
        [DataRow("Agent.Profiles.Http", "HttpProfile.cs", "HttpProfileConfig.cs", "HttpProfileConfig")]
        [DataRow("Agent.Profiles.Smb", "SmbProfile.cs", "SmbProfileConfig.cs", "SmbProfileConfig")]
        [DataRow("Agent.Profiles.Websocket", "WebsocketProfile.cs", "WebsocketProfileConfig.cs", "WebsocketProfileConfig")]
        [DataRow("Agent.Profiles.Discord", "DiscordProfile.cs", "DiscordProfileConfig.cs", "DiscordProfileConfig")]
        [DataRow("Agent.Profiles.GitHub", "GitHubProfile.cs", "GitHubProfileConfig.cs", "GitHubProfileConfig")]
        [DataRow("Agent.Profiles.Zoom", "ZoomProfile.cs", "ZoomProfileConfig.cs", "ZoomProfileConfig")]
        public void ProfileProject_UsesTypedConfigWithoutBaseTemplateOrPlaceholders(
            string profileDirectory,
            string sourceFileName,
            string configFileName,
            string configTypeName)
        {
            string root = FindAgentCodeRoot();
            string dir = Path.Combine(root, profileDirectory);
            string basePath = Path.Combine(dir, "Base.txt");
            string sourcePath = Path.Combine(dir, sourceFileName);
            string configPath = Path.Combine(dir, configFileName);

            Assert.IsFalse(File.Exists(basePath), $"Obsolete Base.txt should not exist at {basePath}");
            Assert.IsTrue(File.Exists(sourcePath), $"Missing profile source at {sourcePath}");
            Assert.IsTrue(File.Exists(configPath), $"Missing profile config at {configPath}");

            string sourceContent = File.ReadAllText(sourcePath);
            string configContent = File.ReadAllText(configPath);

            StringAssert.Contains(sourceContent, $"{configTypeName}.Default");
            StringAssert.Contains(configContent, $"class {configTypeName}");
            StringAssert.Contains(configContent, $"public static {configTypeName} Default");

            string[] forbiddenPlaceholders =
            [
                "%USERAGENT%",
                "%HOSTHEADER%",
                "%CUSTOMHEADERS%",
                "%ZOOM_",
                "ENDPOINT_REPLACE",
                "server_issue_number",
                "client_issue_number",
            ];
            foreach (string token in forbiddenPlaceholders)
            {
                Assert.IsFalse(
                    sourceContent.Contains(token, StringComparison.Ordinal),
                    $"Legacy placeholder '{token}' still present in {profileDirectory}/{sourceFileName}.");
            }
        }

        [TestMethod]
        public async Task HttpProfile_ConfigConstructor_AppliesUrlsAndHeaders()
        {
            var agentConfig = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(agentConfig, logger);
            var mm = new MessageManager(logger);
            var handler = new CapturingHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(crypto.Encrypt("{\"ok\":true}"), Encoding.UTF8, "text/plain"),
            }));

            var profileConfig = new HttpProfileConfig
            {
                CallbackHost = "https://c2.example/",
                CallbackPort = 8443,
                GetUri = "api/get",
                QueryPath = "q",
                PostUri = "api/post",
                HostHeader = "cdn.example",
                UserAgent = "CustomAgent/1.0",
                CustomHeaders =
                [
                    new KeyValuePair<string, string>("X-Token", "secret-val"),
                ],
            };

            var profile = new HttpProfile(agentConfig, crypto, logger, mm, profileConfig, handler);

            string reply = await profile.Send("{\"ping\":1}");

            Assert.AreEqual("{\"ok\":true}", reply);
            Assert.AreEqual(1, handler.Requests.Count);
            HttpRequestMessage req = handler.Requests[0];
            StringAssert.StartsWith(req.RequestUri!.ToString(), "https://c2.example:8443/api/get?q=");
            Assert.AreEqual("cdn.example", req.Headers.Host);
            Assert.AreEqual("CustomAgent/1.0", req.Headers.UserAgent.ToString());
            Assert.IsTrue(req.Headers.TryGetValues("X-Token", out IEnumerable<string>? values));
            CollectionAssert.AreEqual(new[] { "secret-val" }, values!.ToArray());
        }

        [TestMethod]
        public void DefaultProfileConfigs_ArePopulated()
        {
            Assert.IsNotNull(HttpProfileConfig.Default);
            Assert.IsTrue(HttpProfileConfig.Default.CallbackPort > 0);
            Assert.IsNotNull(WebsocketProfileConfig.Default);
            Assert.IsTrue(WebsocketProfileConfig.Default.CallbackPort > 0);
            Assert.IsNotNull(SmbProfileConfig.Default);
            Assert.IsFalse(string.IsNullOrEmpty(SmbProfileConfig.Default.PipeName));
            Assert.IsNotNull(GitHubProfileConfig.Default);
            Assert.IsNotNull(ZoomProfileConfig.Default);
            Assert.IsFalse(string.IsNullOrEmpty(ZoomProfileConfig.Default.ApiBase));
            Assert.IsFalse(string.IsNullOrEmpty(ZoomProfileConfig.Default.OAuthBase));
        }
    }
}
