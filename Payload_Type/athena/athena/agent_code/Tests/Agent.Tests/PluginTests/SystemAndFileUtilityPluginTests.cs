using System.Reflection;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using reg;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class SystemAndFileUtilityPluginTests
    {
        private sealed class FakeListTokenManager : ITokenManager
        {
            public string ListOutput { get; set; } = new TaskResponse
            {
                task_id = "tok-1",
                user_output = "[{\"token_id\":1,\"name\":\"admin\",\"user\":\"CORP\\\\Administrator\"}]",
                completed = true,
            }.ToJson();

            public int getIntegrity() => 2;
            public TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string task_id) => throw new NotImplementedException();
            public bool Impersonate(int i) => throw new NotImplementedException();
            public bool Revert() => throw new NotImplementedException();
            public string List(ServerJob job) => ListOutput;
            public SafeAccessTokenHandle GetImpersonationContext(int id) => throw new NotImplementedException();
            public void RunTaskImpersonated(IPlugin plug, ServerJob job) => throw new NotImplementedException();
            public void HandleFilePluginImpersonated(IFilePlugin plug, ServerJob job, ServerTaskingResponse response) => throw new NotImplementedException();
            public void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message) => throw new NotImplementedException();
        }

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
        public async Task NtlmLurePlugin_CreatesAndCleansUrlFileAndRejectsInvalidExtensions()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ntlm-lure");
            Assert.IsNotNull(plugin, "Failed to load ntlm-lure plugin.");

            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ntlm_lure_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string expectedUrlPath = Path.Combine(tempDir, "test.url");

            try
            {
                // Create .url file
                int beforeCreate = mm.taskResponses.Count;
                using var createJob = MakeJob("ntlm-lure", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "false",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "test.url",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "lure-1");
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

                // Clean .url file
                int beforeClean = mm.taskResponses.Count;
                using var cleanJob = MakeJob("ntlm-lure", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "true",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "test.url",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "lure-2");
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

                // Missing targetIcon for .lnk
                using var missingIcon = MakeJob("ntlm-lure", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "false",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "bad.lnk",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "lure-3");
                await plugin.Execute(missingIcon);
                using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
                {
                    StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "No Target Icon specified");
                }

                // Unsupported extension
                using var badExt = MakeJob("ntlm-lure", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "false",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "invalid.txt",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "lure-4");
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

        [TestMethod]
        public async Task TokenPlugin_OnWindows_RoutesListAndValidatesActionsAndPid()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("token plugin resolves advapi32 on Windows.");
                return;
            }

            // Arrange
            var mm = new TestMessageManager();
            var fakeTokenMgr = new FakeListTokenManager();
            var loader = new PluginLoader(mm) { tokenManager = fakeTokenMgr };
            IPlugin? plugin = loader.LoadPluginFromDisk("token");
            Assert.IsNotNull(plugin, "Failed to load token plugin.");

            // list delegates to ITokenManager.List
            using var listJob = MakeJob("token", new Dictionary<string, string> { ["action"] = "list" }, taskId: "tok-1");
            await plugin.Execute(listJob);
            TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(listResp);
            Assert.IsTrue(listResp.completed);
            using (JsonDocument listDoc = JsonDocument.Parse(listResp.user_output))
            {
                Assert.AreEqual(JsonValueKind.Array, listDoc.RootElement.ValueKind);
                Assert.AreEqual(1, listDoc.RootElement.GetArrayLength());
                Assert.AreEqual(1, listDoc.RootElement[0].GetProperty("token_id").GetInt32());
                Assert.AreEqual("admin", listDoc.RootElement[0].GetProperty("name").GetString());
                Assert.AreEqual(@"CORP\Administrator", listDoc.RootElement[0].GetProperty("user").GetString());
            }

            // missing action
            using var missingAction = MakeJob("token", new Dictionary<string, string>(), taskId: "tok-2");
            await plugin.Execute(missingAction);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("Failed: No action specified.", err.RootElement.GetProperty("error").GetString());
            }

            // invalid action
            using var badAction = MakeJob("token", new Dictionary<string, string> { ["action"] = "unknown" }, taskId: "tok-3");
            await plugin.Execute(badAction);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("Failed: Invalid action specified.", err.RootElement.GetProperty("error").GetString());
            }

            // steal with invalid pid
            using var badPid = MakeJob("token", new Dictionary<string, string> { ["action"] = "steal", ["pid"] = "notanumber" }, taskId: "tok-4");
            await plugin.Execute(badPid);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "invalid pid");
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

            Func<string, string, string, string, bool, bool, (IRegistryKeyAdapter? Key, string Error)> opener =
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
        }

        [TestMethod]
        public async Task NtlmCapturePlugin_StartsAndStopsWithNdJsonEvents()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ntlm-capture");
            Assert.IsNotNull(plugin, "Failed to load ntlm-capture plugin.");

            // Start on ephemeral port 0
            using var startJob = MakeJob("ntlm-capture", new Dictionary<string, object> { ["port"] = 0 }, taskId: "capture-1");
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
            using var stopJob = MakeJob("ntlm-capture", new Dictionary<string, object> { ["port"] = boundPort }, taskId: "capture-2");
            await plugin.Execute(stopJob);

            List<TaskResponse> stopResps = ParseResponses(mm).Skip(beforeStop).Where(r => r.task_id == "capture-2").ToList();
            Assert.AreEqual(2, stopResps.Count);
            using (JsonDocument stoppedDoc = JsonDocument.Parse(stopResps[0].user_output.Trim()))
            {
                Assert.AreEqual("stopped", stoppedDoc.RootElement.GetProperty("event").GetString());
                Assert.AreEqual(boundPort, stoppedDoc.RootElement.GetProperty("port").GetInt32());
            }
            Assert.IsTrue(stopResps[1].completed);
            Assert.AreEqual(string.Empty, stopResps[1].user_output);

            // Wait for background ListenerWorker on capture-1 to emit its stopped event and complete
            List<TaskResponse> capture1Resps = new();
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

                capture1Resps = snapshot
                    .Where(json => json is not null)
                    .Select(json => JsonSerializer.Deserialize<TaskResponse>(json)!)
                    .Where(r => r.task_id == "capture-1")
                    .ToList();

                if (capture1Resps.Any(r => r.completed))
                {
                    break;
                }

                await Task.Delay(25);
            }

            Assert.IsTrue(capture1Resps.Any(r => r.completed), "Expected capture-1 to receive completed == true after stop.");
            Assert.IsFalse(capture1Resps.Any(r => r.status == "error"), "Stopping ntlm-capture should not emit error status on capture-1.");

            List<JsonDocument> capture1Events = capture1Resps
                .Where(r => !string.IsNullOrWhiteSpace(r.user_output))
                .SelectMany(r => r.user_output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .Select(line => JsonDocument.Parse(line.Trim()))
                .ToList();
            try
            {
                JsonElement stoppedEvent = capture1Events
                    .Select(d => d.RootElement)
                    .Single(e => e.GetProperty("event").GetString() == "stopped");
                Assert.AreEqual(boundPort, stoppedEvent.GetProperty("port").GetInt32());
            }
            finally
            {
                foreach (JsonDocument d in capture1Events)
                {
                    d.Dispose();
                }
            }
        }
    }
}
