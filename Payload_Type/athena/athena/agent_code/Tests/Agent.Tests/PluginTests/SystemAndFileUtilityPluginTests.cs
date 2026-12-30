using System.Buffers.Binary;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using reg;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class SystemAndFileUtilityPluginTests
    {
        private static ServerJob MakeJob(string command, object parameters, string taskId = "util-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private static JsonDocument ParseError(TaskResponse? response)
        {
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            return JsonDocument.Parse(response.user_output);
        }

        private static List<TaskResponse> ParseResponses(TestMessageManager mm) =>
            mm.taskResponses.Select(json => JsonSerializer.Deserialize<TaskResponse>(json)!).ToList();

        [TestMethod]
        public async Task TimestompPlugin_CopiesTimestampsFromSourceToDestination()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("timestomp");
            Assert.IsNotNull(plugin, "Failed to load timestomp plugin.");

            string src = Path.Combine(Path.GetTempPath(), $"athena_ts_src_{Guid.NewGuid():N}.txt");
            string dst = Path.Combine(Path.GetTempPath(), $"athena_ts_dst_{Guid.NewGuid():N}.txt");
            File.WriteAllText(src, "source");
            File.WriteAllText(dst, "destination");

            DateTime expectedWrite = new DateTime(2021, 5, 14, 10, 30, 0, DateTimeKind.Local);
            DateTime expectedAccess = new DateTime(2022, 6, 15, 11, 45, 0, DateTimeKind.Local);
            File.SetLastWriteTime(src, expectedWrite);
            File.SetLastAccessTime(src, expectedAccess);

            try
            {
                using var job = MakeJob("timestomp", new Dictionary<string, string>
                {
                    ["source"] = src,
                    ["destination"] = dst,
                }, taskId: "ts-1");

                // Act
                await plugin.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                using (JsonDocument doc = JsonDocument.Parse(response.user_output))
                {
                    Assert.AreEqual(src, doc.RootElement.GetProperty("source").GetString());
                    Assert.AreEqual(dst, doc.RootElement.GetProperty("destination").GetString());
                    Assert.IsTrue(doc.RootElement.GetProperty("timestomped").GetBoolean());
                }
                Assert.AreEqual(File.GetLastWriteTime(src), File.GetLastWriteTime(dst));
                Assert.AreEqual(File.GetLastAccessTime(src), File.GetLastAccessTime(dst));
                if (OperatingSystem.IsWindows())
                {
                    Assert.AreEqual(File.GetCreationTime(src), File.GetCreationTime(dst));
                }

                // Missing destination returns structured error
                using var badJob = MakeJob("timestomp", new Dictionary<string, string>
                {
                    ["source"] = src,
                    ["destination"] = Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.txt"),
                }, taskId: "ts-2");
                await plugin.Execute(badJob);
                using JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput()));
                StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "Destination file doesn't exist");
            }
            finally
            {
                if (File.Exists(src)) File.Delete(src);
                if (File.Exists(dst)) File.Delete(dst);
            }
        }

        [TestMethod]
        public async Task CropPlugin_CreatesAndCleansUrlFileAndRejectsInvalidExtensions()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("crop");
            Assert.IsNotNull(plugin, "Failed to load crop plugin.");

            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_crop_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string expectedUrlPath = Path.Combine(tempDir, "test.url");

            try
            {
                // Create .url file
                int beforeCreate = mm.taskResponses.Count;
                using var createJob = MakeJob("crop", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "false",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "test.url",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "crop-1");
                await plugin.Execute(createJob);

                Assert.IsTrue(File.Exists(expectedUrlPath));
                string content = File.ReadAllText(expectedUrlPath);
                StringAssert.Contains(content, "[InternetShortcut]");
                StringAssert.Contains(content, @"\\example.invalid\share");

                List<TaskResponse> createResps = ParseResponses(mm).Skip(beforeCreate).ToList();
                Assert.AreEqual(2, createResps.Count);
                Assert.IsFalse(createResps[0].completed);
                Assert.IsTrue(createResps[1].completed);
                Assert.AreEqual(string.Empty, createResps[1].user_output);
                using (JsonDocument createDoc = JsonDocument.Parse(createResps[0].user_output.Trim()))
                {
                    Assert.AreEqual("create", createDoc.RootElement.GetProperty("action").GetString());
                    Assert.AreEqual(expectedUrlPath, createDoc.RootElement.GetProperty("path").GetString());
                    Assert.IsTrue(createDoc.RootElement.GetProperty("success").GetBoolean());
                    Assert.AreEqual(JsonValueKind.Null, createDoc.RootElement.GetProperty("error").ValueKind);
                }

                // Clean .url file without targetPath
                int beforeClean = mm.taskResponses.Count;
                using var cleanJob = MakeJob("crop", new Dictionary<string, string>
                {
                    ["clean"] = "true",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "test.url",
                }, taskId: "crop-2");
                await plugin.Execute(cleanJob);
                Assert.IsFalse(File.Exists(expectedUrlPath));

                List<TaskResponse> cleanResps = ParseResponses(mm).Skip(beforeClean).ToList();
                Assert.AreEqual(2, cleanResps.Count);
                Assert.IsTrue(cleanResps[1].completed);
                Assert.AreEqual(string.Empty, cleanResps[1].user_output);
                using (JsonDocument cleanDoc = JsonDocument.Parse(cleanResps[0].user_output.Trim()))
                {
                    Assert.AreEqual("clean", cleanDoc.RootElement.GetProperty("action").GetString());
                    Assert.AreEqual(expectedUrlPath, cleanDoc.RootElement.GetProperty("path").GetString());
                    Assert.IsTrue(cleanDoc.RootElement.GetProperty("success").GetBoolean());
                    Assert.AreEqual(JsonValueKind.Null, cleanDoc.RootElement.GetProperty("error").ValueKind);
                }

                // Clean .lnk file without targetPath or targetIcon
                string expectedLnkPath = Path.Combine(tempDir, "dummy.lnk");
                File.WriteAllText(expectedLnkPath, "lnk-placeholder");
                using var cleanLnkJob = MakeJob("crop", new Dictionary<string, string>
                {
                    ["clean"] = "true",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "dummy.lnk",
                }, taskId: "crop-2b");
                await plugin.Execute(cleanLnkJob);
                Assert.IsFalse(File.Exists(expectedLnkPath));

                // Missing targetIcon for .lnk
                using var missingIcon = MakeJob("crop", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "false",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "bad.lnk",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "crop-3");
                await plugin.Execute(missingIcon);
                using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
                {
                    StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "No Target Icon specified");
                }

                // Unsupported extension
                using var badExt = MakeJob("crop", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "false",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "invalid.txt",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "crop-4");
                await plugin.Execute(badExt);
                using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
                {
                    StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "Not a valid file");
                }
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        private sealed class FakeRegistryKeyAdapter : IRegistryKeyAdapter
        {
            public List<string> Subkeys { get; } = new() { "ChildKey" };
            public Dictionary<string, (object Value, RegValueKind Kind)> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

            public string[] GetSubKeyNames() => Subkeys.ToArray();
            public string[] GetValueNames() => Values.Keys.ToArray();
            public RegValueKind GetValueKind(string name) => Values[name].Kind;
            public object? GetValue(string name) => Values.TryGetValue(name, out var entry) ? entry.Value : null;
            public void SetValue(string name, object value, RegValueKind valueKind) => Values[name] = (value, valueKind);
            public void DeleteValue(string name, bool throwOnMissingValue)
            {
                if (!Values.Remove(name) && throwOnMissingValue)
                {
                    throw new ArgumentException($"No value exists with that name: {name}");
                }
            }

            public void Dispose()
            {
            }
        }

        private static IPlugin CreateRegPluginWithStore(TestMessageManager mm, FakeRegistryKeyAdapter store)
        {
            Assembly regAsm = Assembly.Load("reg, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            Type? pluginType = regAsm.GetTypes().FirstOrDefault(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            Assert.IsNotNull(pluginType, "Failed to find reg plugin type.");

            RegistryKeyOpener opener =
                (_, _, _, _, _, _) => (store, string.Empty);

            object? instance = Activator.CreateInstance(
                pluginType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, opener },
                culture: null);
            Assert.IsNotNull(instance, "Failed to construct reg plugin with custom opener.");
            return (IPlugin)instance;
        }

        [TestMethod]
        public async Task RegPlugin_OnWindows_AddsQueriesAndDeletesRegistryValue()
        {
            var mm = new TestMessageManager();
            var fakeStore = new FakeRegistryKeyAdapter();
            IPlugin plugin = CreateRegPluginWithStore(mm, fakeStore);

            string subKey = @"Software\AthenaRegTest";
            string fullKeyPath = $@"HKCU\{subKey}";

            // Add value
            using var addJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "add",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "TestVal",
                ["keyValue"] = "hello",
                ["keyType"] = "string",
                ["hostName"] = "",
            }, taskId: "reg-1");
            await plugin.Execute(addJob);
            TaskResponse? addResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(addResp);
            Assert.IsTrue(addResp.completed);
            using (JsonDocument addDoc = JsonDocument.Parse(addResp.user_output))
            {
                Assert.AreEqual("add", addDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual("HKCU", addDoc.RootElement.GetProperty("hive").GetString());
                Assert.AreEqual(subKey, addDoc.RootElement.GetProperty("key").GetString());
                Assert.AreEqual("TestVal", addDoc.RootElement.GetProperty("name").GetString());
                Assert.AreEqual("string", addDoc.RootElement.GetProperty("type").GetString());
                Assert.IsTrue(addDoc.RootElement.GetProperty("added").GetBoolean());
            }

            // Add binary, multi_string, and dword values to verify formatting
            using var addBinJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "add",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "BinaryVal",
                ["keyValue"] = Convert.ToBase64String(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }),
                ["keyType"] = "binary",
                ["hostName"] = "",
            }, taskId: "reg-1b");
            await plugin.Execute(addBinJob);

            using var addMultiJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "add",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "MultiVal",
                ["keyValue"] = "one,two,three",
                ["keyType"] = "multi_string",
                ["hostName"] = "",
            }, taskId: "reg-1c");
            await plugin.Execute(addMultiJob);

            using var addDwordJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "add",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "DwordVal",
                ["keyValue"] = "42",
                ["keyType"] = "dword",
                ["hostName"] = "",
            }, taskId: "reg-1d");
            await plugin.Execute(addDwordJob);

            // Query key
            using var queryJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "query",
                ["keyPath"] = fullKeyPath,
                ["hostName"] = "",
            }, taskId: "reg-2");
            await plugin.Execute(queryJob);
            TaskResponse? queryResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(queryResp);
            Assert.IsTrue(queryResp.completed);
            using (JsonDocument queryDoc = JsonDocument.Parse(queryResp.user_output))
            {
                Assert.AreEqual("query", queryDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual("HKCU", queryDoc.RootElement.GetProperty("hive").GetString());
                Assert.AreEqual(subKey, queryDoc.RootElement.GetProperty("key").GetString());
                Assert.AreEqual("ChildKey", queryDoc.RootElement.GetProperty("subkeys")[0].GetString());
                JsonElement values = queryDoc.RootElement.GetProperty("values");
                Assert.AreEqual(4, values.GetArrayLength());

                Dictionary<string, (string Type, string Value)> byName = values.EnumerateArray().ToDictionary(
                    v => v.GetProperty("name").GetString()!,
                    v => (v.GetProperty("type").GetString()!, v.GetProperty("value").GetString()!));

                Assert.AreEqual(("String", "hello"), byName["TestVal"]);
                Assert.AreEqual(("Binary", "DE AD BE EF"), byName["BinaryVal"]);
                Assert.AreEqual(("MultiString", "one, two, three"), byName["MultiVal"]);
                Assert.AreEqual(("DWord", "42"), byName["DwordVal"]);
            }

            // Delete value
            using var delJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "delete",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "TestVal",
                ["hostName"] = "",
            }, taskId: "reg-3");
            await plugin.Execute(delJob);
            TaskResponse? delResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(delResp);
            Assert.IsTrue(delResp.completed);
            using (JsonDocument delDoc = JsonDocument.Parse(delResp.user_output))
            {
                Assert.AreEqual("delete", delDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual("TestVal", delDoc.RootElement.GetProperty("name").GetString());
                Assert.IsTrue(delDoc.RootElement.GetProperty("deleted").GetBoolean());
            }

            // Invalid action returns structured error
            using var badActionJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "bogus",
                ["keyPath"] = fullKeyPath,
            }, taskId: "reg-4");
            await plugin.Execute(badActionJob);
            using JsonDocument badErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput()));
            Assert.AreEqual("invalid_action", badErr.RootElement.GetProperty("code").GetString());

            // Invalid base64 for binary returns structured error instead of writing 0 bytes
            using var badBinJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "add",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "BadBin",
                ["keyValue"] = "not-valid-base64!!!",
                ["keyType"] = "binary",
            }, taskId: "reg-5");
            await plugin.Execute(badBinJob);
            using JsonDocument badBinErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput()));
            Assert.AreEqual("reg_add_error", badBinErr.RootElement.GetProperty("code").GetString());
            Assert.IsFalse(fakeStore.Values.ContainsKey("BadBin"));

            // Hex DWORD and invalid DWORD handling
            using var hexDwordJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "add",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "HexDword",
                ["keyValue"] = "0x2A",
                ["keyType"] = "dword",
            }, taskId: "reg-6");
            await plugin.Execute(hexDwordJob);
            Assert.AreEqual(42, fakeStore.Values["HexDword"].Value);

            using var badDwordJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "add",
                ["keyPath"] = fullKeyPath,
                ["keyName"] = "BadDword",
                ["keyValue"] = "notanumber",
                ["keyType"] = "dword",
            }, taskId: "reg-7");
            await plugin.Execute(badDwordJob);
            using JsonDocument badDwordErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput()));
            Assert.AreEqual("reg_add_error", badDwordErr.RootElement.GetProperty("code").GetString());
            Assert.IsFalse(fakeStore.Values.ContainsKey("BadDword"));

            // Path normalization trims whitespace and redundant backslashes
            using var messyPathJob = MakeJob("reg", new Dictionary<string, string>
            {
                ["action"] = "query",
                ["keyPath"] = @"  HKEY_CLASSES_ROOT\\CLSID\\  ",
            }, taskId: "reg-8");
            await plugin.Execute(messyPathJob);
            TaskResponse? messyResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(messyResp);
            using (JsonDocument messyDoc = JsonDocument.Parse(messyResp.user_output))
            {
                Assert.AreEqual("HKCR", messyDoc.RootElement.GetProperty("hive").GetString());
                Assert.AreEqual("CLSID", messyDoc.RootElement.GetProperty("key").GetString());
            }
        }

        [TestMethod]
        public async Task FarmerPlugin_StartsAndStopsWithNdJsonEvents()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("farmer");
            Assert.IsNotNull(plugin, "Failed to load farmer plugin.");

            // Start on ephemeral port 0
            using var startJob = MakeJob("farmer", new Dictionary<string, object> { ["port"] = 0 }, taskId: "farm-1");
            await plugin.Execute(startJob);

            List<TaskResponse> afterStart = ParseResponses(mm);
            Assert.IsTrue(afterStart.Count >= 1);
            Assert.IsFalse(afterStart[0].completed);
            int boundPort;
            using (JsonDocument startedDoc = JsonDocument.Parse(afterStart[0].user_output.Trim()))
            {
                Assert.AreEqual("started", startedDoc.RootElement.GetProperty("event").GetString());
                boundPort = startedDoc.RootElement.GetProperty("port").GetInt32();
                Assert.IsTrue(boundPort > 0);
            }

            // Stop server
            int beforeStop = mm.taskResponses.Count;
            using var stopJob = MakeJob("farmer", new Dictionary<string, object> { ["port"] = boundPort }, taskId: "farm-2");
            await plugin.Execute(stopJob);

            List<TaskResponse> stopResps = ParseResponses(mm).Skip(beforeStop).Where(r => r.task_id == "farm-2").ToList();
            Assert.AreEqual(2, stopResps.Count);
            using (JsonDocument stoppedDoc = JsonDocument.Parse(stopResps[0].user_output.Trim()))
            {
                Assert.AreEqual("stopped", stoppedDoc.RootElement.GetProperty("event").GetString());
                Assert.AreEqual(boundPort, stoppedDoc.RootElement.GetProperty("port").GetInt32());
            }
            Assert.IsTrue(stopResps[1].completed);
            Assert.AreEqual(string.Empty, stopResps[1].user_output);

            // Wait for background ListenerWorker on farm-1 to emit its stopped event and complete
            List<TaskResponse> farm1Resps = new();
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                string[] snapshot;
                try
                {
                    snapshot = mm.taskResponses.ToArray();
                }
                catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
                {
                    await Task.Delay(25);
                    continue;
                }

                farm1Resps = snapshot
                    .Where(json => json is not null)
                    .Select(json => JsonSerializer.Deserialize<TaskResponse>(json)!)
                    .Where(r => r.task_id == "farm-1")
                    .ToList();

                if (farm1Resps.Any(r => r.completed))
                {
                    break;
                }

                await Task.Delay(25);
            }

            Assert.IsTrue(farm1Resps.Any(r => r.completed), "Expected farm-1 to receive completed == true after stop.");
            Assert.IsFalse(farm1Resps.Any(r => r.status == "error"), "Stopping farmer should not emit error status on farm-1.");

            List<JsonDocument> farm1Events = farm1Resps
                .Where(r => !string.IsNullOrWhiteSpace(r.user_output))
                .SelectMany(r => r.user_output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .Select(line => JsonDocument.Parse(line.Trim()))
                .ToList();
            try
            {
                JsonElement stoppedEvent = farm1Events
                    .Select(d => d.RootElement)
                    .Single(e => e.GetProperty("event").GetString() == "stopped");
                Assert.AreEqual(boundPort, stoppedEvent.GetProperty("port").GetInt32());
            }
            finally
            {
                foreach (JsonDocument d in farm1Events)
                {
                    d.Dispose();
                }
            }
        }

        [TestMethod]
        public async Task FarmerPlugin_BasicAuthCapture_ReportsCredentialAndAlertWithoutLeakingPasswordAndDeduplicates()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("farmer");
            Assert.IsNotNull(plugin, "Failed to load farmer plugin.");

            using var startJob = MakeJob("farmer", new Dictionary<string, object> { ["port"] = 0, ["auth"] = "basic" }, taskId: "farm-basic");
            await plugin.Execute(startJob);

            int boundPort;
            using (JsonDocument startedDoc = JsonDocument.Parse(ParseResponses(mm)[0].user_output.Trim()))
            {
                boundPort = startedDoc.RootElement.GetProperty("port").GetInt32();
            }

            try
            {
                // Act — unauthenticated request receives 401 Basic challenge
                using (var client = new TcpClient())
                {
                    await client.ConnectAsync("127.0.0.1", boundPort);
                    using NetworkStream stream = client.GetStream();
                    string challengeResp = await SendHttpAndReadHeadersAsync(
                        stream,
                        "GET /share HTTP/1.1\r\nHost: localhost\r\nConnection: Close\r\n\r\n");
                    StringAssert.Contains(challengeResp, "401 Unauthorized");
                    StringAssert.Contains(challengeResp, "WWW-Authenticate: Basic realm=\"SMB\"");
                }

                // Act — send Basic auth credentials twice (second must be deduplicated)
                string basicHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes(@"CORP\bob:S3cret!"));
                for (int i = 0; i < 2; i++)
                {
                    using var client = new TcpClient();
                    await client.ConnectAsync("127.0.0.1", boundPort);
                    using NetworkStream stream = client.GetStream();
                    string okResp = await SendHttpAndReadHeadersAsync(
                        stream,
                        $"GET /share HTTP/1.1\r\nHost: localhost\r\nAuthorization: Basic {basicHeader}\r\nConnection: Close\r\n\r\n");
                    StringAssert.Contains(okResp, "200 OK");
                }

                List<CaptureTaskResponse> captures = await WaitForCaptureResponsesAsync(mm, "farm-basic", expectedCount: 1);
                await Task.Delay(150);
                List<CaptureTaskResponse> allCaptures = SnapshotCaptureResponses(mm, "farm-basic");

                // Assert
                Assert.AreEqual(1, captures.Count);
                Assert.AreEqual(1, allCaptures.Count, "Duplicate Basic auth capture should be deduplicated.");

                CaptureTaskResponse capture = allCaptures[0];
                Assert.IsFalse(capture.completed);
                using (JsonDocument evDoc = JsonDocument.Parse(capture.user_output.Trim()))
                {
                    Assert.AreEqual("credential_captured", evDoc.RootElement.GetProperty("event").GetString());
                    Assert.AreEqual("bob", evDoc.RootElement.GetProperty("user").GetString());
                    Assert.AreEqual("CORP", evDoc.RootElement.GetProperty("realm").GetString());
                    Assert.AreEqual("S3cret!", evDoc.RootElement.GetProperty("password").GetString());
                }

                Assert.IsNotNull(capture.credentials);
                Assert.AreEqual(1, capture.credentials.Count);
                Assert.AreEqual("plaintext", capture.credentials[0].CredentialType);
                Assert.AreEqual("bob", capture.credentials[0].Account);
                Assert.AreEqual("CORP", capture.credentials[0].Realm);
                Assert.AreEqual("S3cret!", capture.credentials[0].Credential);
                Assert.IsFalse(string.IsNullOrWhiteSpace(capture.credentials[0].Comment));

                Assert.IsNotNull(capture.alerts);
                Assert.AreEqual(1, capture.alerts.Count);
                ReportedAlert alert = capture.alerts[0];
                Assert.AreEqual("farmer", alert.Source);
                Assert.AreEqual("warning", alert.Level);
                Assert.IsTrue(alert.SendWebhook);
                Assert.IsFalse(alert.Alert.Contains("S3cret!", StringComparison.Ordinal));
                Assert.IsNotNull(alert.WebhookAlert);
                Assert.AreEqual("credential_captured", alert.WebhookAlert["event"]);
                Assert.IsFalse(JsonSerializer.Serialize(alert.WebhookAlert).Contains("S3cret!", StringComparison.Ordinal));
            }
            finally
            {
                using var stopJob = MakeJob("farmer", new Dictionary<string, object> { ["port"] = boundPort }, taskId: "farm-basic-stop");
                await plugin.Execute(stopJob);
            }
        }

        [TestMethod]
        public async Task FarmerPlugin_NtlmCapture_ReportsHashCredentialAndAlert()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("farmer");
            Assert.IsNotNull(plugin, "Failed to load farmer plugin.");

            using var startJob = MakeJob("farmer", new Dictionary<string, object> { ["port"] = 0, ["auth"] = "ntlm" }, taskId: "farm-ntlm");
            await plugin.Execute(startJob);

            int boundPort;
            using (JsonDocument startedDoc = JsonDocument.Parse(ParseResponses(mm)[0].user_output.Trim()))
            {
                boundPort = startedDoc.RootElement.GetProperty("port").GetInt32();
            }

            try
            {
                string serverChallengeHex;
                var fileTimeUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).ToFileTimeUtc();
                byte[] clientChallenge = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };

                // Act — perform 2-step NTLMSSP handshake on a single keep-alive TCP connection
                using (var client = new TcpClient())
                {
                    await client.ConnectAsync("127.0.0.1", boundPort);
                    using NetworkStream stream = client.GetStream();

                    byte[] type1 = BuildNtlmType1();
                    string challengeResp = await SendHttpAndReadHeadersAsync(
                        stream,
                        $"GET /dav HTTP/1.1\r\nHost: localhost\r\nAuthorization: NTLM {Convert.ToBase64String(type1)}\r\nConnection: Keep-Alive\r\n\r\n");
                    StringAssert.Contains(challengeResp, "401 Unauthorized");

                    string challengeLine = challengeResp
                        .Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                        .Single(l => l.StartsWith("WWW-Authenticate: NTLM ", StringComparison.OrdinalIgnoreCase));
                    byte[] type2 = Convert.FromBase64String(challengeLine["WWW-Authenticate: NTLM ".Length..].Trim());
                    serverChallengeHex = Convert.ToHexString(type2, 24, 8);

                    byte[] type3 = BuildNtlmV2Type3("CORP", "alice", "WS01", fileTimeUtc, clientChallenge);
                    string okResp = await SendHttpAndReadHeadersAsync(
                        stream,
                        $"GET /dav HTTP/1.1\r\nHost: localhost\r\nAuthorization: NTLM {Convert.ToBase64String(type3)}\r\nConnection: Keep-Alive\r\n\r\n");
                    StringAssert.Contains(okResp, "200 OK");
                }

                List<CaptureTaskResponse> captures = await WaitForCaptureResponsesAsync(mm, "farm-ntlm", expectedCount: 1);

                // Assert
                Assert.AreEqual(1, captures.Count);
                CaptureTaskResponse capture = captures[0];
                string expectedPrefix = $"alice::CORP:{serverChallengeHex}:";

                using (JsonDocument evDoc = JsonDocument.Parse(capture.user_output.Trim()))
                {
                    Assert.AreEqual("hash_captured", evDoc.RootElement.GetProperty("event").GetString());
                    Assert.AreEqual("alice", evDoc.RootElement.GetProperty("user").GetString());
                    Assert.AreEqual("CORP", evDoc.RootElement.GetProperty("realm").GetString());
                    Assert.AreEqual(serverChallengeHex, evDoc.RootElement.GetProperty("challenge").GetString());
                    Assert.AreEqual("1122334455667788", evDoc.RootElement.GetProperty("client_challenge").GetString());
                    Assert.AreEqual("2026-01-02 03:04:05", evDoc.RootElement.GetProperty("timestamp").GetString());
                    StringAssert.StartsWith(evDoc.RootElement.GetProperty("hash").GetString(), expectedPrefix);
                }

                Assert.IsNotNull(capture.credentials);
                Assert.AreEqual(1, capture.credentials.Count);
                Assert.AreEqual("hash", capture.credentials[0].CredentialType);
                Assert.AreEqual("alice", capture.credentials[0].Account);
                Assert.AreEqual("CORP", capture.credentials[0].Realm);
                StringAssert.StartsWith(capture.credentials[0].Credential, expectedPrefix);
                using (JsonDocument metaDoc = JsonDocument.Parse(capture.credentials[0].Metadata!))
                {
                    Assert.AreEqual("ntlm", metaDoc.RootElement.GetProperty("auth").GetString());
                    Assert.AreEqual(boundPort, metaDoc.RootElement.GetProperty("port").GetInt32());
                }

                Assert.IsNotNull(capture.alerts);
                Assert.AreEqual(1, capture.alerts.Count);
                Assert.AreEqual("farmer", capture.alerts[0].Source);
                Assert.AreEqual("warning", capture.alerts[0].Level);
                Assert.IsTrue(capture.alerts[0].SendWebhook);
                Assert.AreEqual("hash_captured", capture.alerts[0].WebhookAlert!["event"]);
            }
            finally
            {
                using var stopJob = MakeJob("farmer", new Dictionary<string, object> { ["port"] = boundPort }, taskId: "farm-ntlm-stop");
                await plugin.Execute(stopJob);
            }
        }

        private static async Task<string> SendHttpAndReadHeadersAsync(NetworkStream stream, string request)
        {
            byte[] reqBytes = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(reqBytes);
            await stream.FlushAsync();

            var buffer = new byte[4096];
            var received = new StringBuilder();
            while (true)
            {
                int read = await stream.ReadAsync(buffer);
                if (read <= 0)
                {
                    break;
                }

                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
                string text = received.ToString();
                int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (headerEnd >= 0)
                {
                    return text[..headerEnd];
                }
            }

            return received.ToString();
        }

        private static List<CaptureTaskResponse> SnapshotCaptureResponses(TestMessageManager mm, string taskId)
        {
            string[] snapshot;
            while (true)
            {
                try
                {
                    snapshot = mm.taskResponses.ToArray();
                    break;
                }
                catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException)
                {
                    Thread.Sleep(10);
                }
            }

            return snapshot
                .Where(json => !string.IsNullOrWhiteSpace(json))
                .Select(json => JsonSerializer.Deserialize<CaptureTaskResponse>(json)!)
                .Where(r => r.task_id == taskId && r.credentials is { Count: > 0 })
                .ToList();
        }

        private static async Task<List<CaptureTaskResponse>> WaitForCaptureResponsesAsync(TestMessageManager mm, string taskId, int expectedCount)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                List<CaptureTaskResponse> captures = SnapshotCaptureResponses(mm, taskId);
                if (captures.Count >= expectedCount)
                {
                    return captures;
                }

                await Task.Delay(25);
            }

            return SnapshotCaptureResponses(mm, taskId);
        }

        private static byte[] BuildNtlmType1()
        {
            var msg = new byte[32];
            "NTLMSSP\0"u8.CopyTo(msg);
            BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(12), 0xE2088205U);
            return msg;
        }

        private static byte[] BuildNtlmV2Type3(string domain, string user, string host, long fileTimeUtc, byte[] clientChallenge)
        {
            byte[] lmBytes = new byte[24];
            byte[] ntBytes = new byte[40];
            Array.Fill<byte>(ntBytes, 0xAA, 0, 16);
            ntBytes[16] = 1;
            ntBytes[17] = 1;
            BinaryPrimitives.WriteInt64LittleEndian(ntBytes.AsSpan(24), fileTimeUtc);
            clientChallenge.CopyTo(ntBytes, 32);

            byte[] domainBytes = Encoding.Unicode.GetBytes(domain);
            byte[] userBytes = Encoding.Unicode.GetBytes(user);
            byte[] hostBytes = Encoding.Unicode.GetBytes(host);

            const int headerSize = 64;
            var msg = new byte[headerSize + lmBytes.Length + ntBytes.Length + domainBytes.Length + userBytes.Length + hostBytes.Length];
            "NTLMSSP\0"u8.CopyTo(msg);
            BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(8), 3);

            int offset = headerSize;
            WriteSecBuf(msg, 12, lmBytes, ref offset);
            WriteSecBuf(msg, 20, ntBytes, ref offset);
            WriteSecBuf(msg, 28, domainBytes, ref offset);
            WriteSecBuf(msg, 36, userBytes, ref offset);
            WriteSecBuf(msg, 44, hostBytes, ref offset);
            BinaryPrimitives.WriteUInt32LittleEndian(msg.AsSpan(60), 0xE2088205U);
            return msg;
        }

        private static void WriteSecBuf(byte[] message, int headerOffset, byte[] payload, ref int dataOffset)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(headerOffset), (ushort)payload.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(headerOffset + 2), (ushort)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(headerOffset + 4), (uint)dataOffset);
            payload.CopyTo(message, dataOffset);
            dataOffset += payload.Length;
        }
    }
}
