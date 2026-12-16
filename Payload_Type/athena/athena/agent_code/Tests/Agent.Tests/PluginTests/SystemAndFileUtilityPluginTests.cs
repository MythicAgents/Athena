using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class SystemAndFileUtilityPluginTests
    {
        private sealed class FakeListTokenManager : ITokenManager
        {
            public string ListOutput { get; set; } = "{\"task_id\":\"tok-1\",\"user_output\":\"token-list-ok\",\"completed\":true}";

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
                StringAssert.Contains(response.user_output, "Time attributes applied");
                Assert.AreEqual(File.GetLastWriteTime(src), File.GetLastWriteTime(dst));
                Assert.AreEqual(File.GetLastAccessTime(src), File.GetLastAccessTime(dst));
                if (OperatingSystem.IsWindows())
                {
                    Assert.AreEqual(File.GetCreationTime(src), File.GetCreationTime(dst));
                }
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

                // Clean .url file
                using var cleanJob = MakeJob("crop", new Dictionary<string, string>
                {
                    ["recurse"] = "false",
                    ["clean"] = "true",
                    ["targetLocation"] = tempDir,
                    ["targetFilename"] = "test.url",
                    ["targetPath"] = @"\\example.invalid\share",
                }, taskId: "crop-2");
                await plugin.Execute(cleanJob);
                Assert.IsFalse(File.Exists(expectedUrlPath));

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
                TaskResponse? lnkResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(lnkResp);
                Assert.AreEqual("error", lnkResp.status);
                StringAssert.Contains(lnkResp.user_output, "No Target Icon specified");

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
                TaskResponse? extResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(extResp);
                Assert.AreEqual("error", extResp.status);
                StringAssert.Contains(extResp.user_output, "Not a valid file");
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
            Assert.AreEqual("token-list-ok", listResp.user_output);

            // missing action
            using var missingAction = MakeJob("token", new Dictionary<string, string>(), taskId: "tok-2");
            await plugin.Execute(missingAction);
            TaskResponse? missingResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingResp);
            Assert.AreEqual("error", missingResp.status);
            Assert.AreEqual("Failed: No action specified.", missingResp.user_output);

            // invalid action
            using var badAction = MakeJob("token", new Dictionary<string, string> { ["action"] = "unknown" }, taskId: "tok-3");
            await plugin.Execute(badAction);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);
            Assert.AreEqual("Failed: Invalid action specified.", badResp.user_output);

            // steal with invalid pid
            using var badPid = MakeJob("token", new Dictionary<string, string> { ["action"] = "steal", ["pid"] = "notanumber" }, taskId: "tok-4");
            await plugin.Execute(badPid);
            TaskResponse? pidResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(pidResp);
            Assert.AreEqual("error", pidResp.status);
            StringAssert.Contains(pidResp.user_output, "invalid pid");
        }
    }
}
