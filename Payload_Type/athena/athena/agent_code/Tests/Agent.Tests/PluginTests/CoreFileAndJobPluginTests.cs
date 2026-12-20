using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class CoreFileAndJobPluginTests
    {
        private static (IPlugin Plugin, TestMessageManager MessageManager) LoadPlugin(string name)
        {
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk(name);
            Assert.IsNotNull(plugin, $"Failed to load {name} plugin.");
            return (plugin, mm);
        }

        private static ServerJob MakeJob(string command, object parameters, string taskId = "task-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        [TestMethod]
        public async Task JobsPlugin_ReturnsActiveJobIdsAndCommands()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("jobs");
            using var jobA = new ServerJob(new ServerTask { id = "j-1", command = "sleep" }) { started = true };
            using var jobB = new ServerJob(new ServerTask { id = "j-2", command = "tail" }) { started = false };
            mm.AddJob(jobA);
            mm.AddJob(jobB);
            using var listJob = MakeJob("jobs", new Dictionary<string, string>(), taskId: "list-1");

            // Act
            await plugin.Execute(listJob);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);

            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            JsonElement root = doc.RootElement;
            Assert.AreEqual(JsonValueKind.Array, root.ValueKind);
            Assert.AreEqual(2, root.GetArrayLength());

            JsonElement entryA = root.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "j-1");
            Assert.AreEqual("sleep", entryA.GetProperty("command").GetString());
            Assert.AreEqual("started", entryA.GetProperty("status").GetString());

            JsonElement entryB = root.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "j-2");
            Assert.AreEqual("tail", entryB.GetProperty("command").GetString());
            Assert.AreEqual("queued", entryB.GetProperty("status").GetString());
        }

        [TestMethod]
        public async Task JobKillPlugin_CancelsExistingJobAndErrorsOnMissingOrUnknownId()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("job-kill");
            using var targetJob = new ServerJob(new ServerTask { id = "victim-1", command = "tail" });
            mm.AddJob(targetJob);

            // Missing id
            using var missingIdJob = MakeJob("job-kill", new Dictionary<string, string>(), taskId: "jk-1");
            await plugin.Execute(missingIdJob);
            TaskResponse? missingRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingRes);
            Assert.AreEqual("error", missingRes.status);
            using (JsonDocument missingDoc = JsonDocument.Parse(missingRes.user_output))
            {
                Assert.AreEqual("Missing job id.", missingDoc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("invalid_arguments", missingDoc.RootElement.GetProperty("code").GetString());
            }

            // Unknown id
            using var unknownIdJob = MakeJob("job-kill", new Dictionary<string, string> { ["id"] = "nope" }, taskId: "jk-2");
            await plugin.Execute(unknownIdJob);
            TaskResponse? unknownRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unknownRes);
            Assert.AreEqual("error", unknownRes.status);
            using (JsonDocument unknownDoc = JsonDocument.Parse(unknownRes.user_output))
            {
                Assert.AreEqual("Job not found.", unknownDoc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("not_found", unknownDoc.RootElement.GetProperty("code").GetString());
            }

            // Valid id
            using var killJob = MakeJob("job-kill", new Dictionary<string, string> { ["id"] = "victim-1" }, taskId: "jk-3");
            await plugin.Execute(killJob);
            TaskResponse? okRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(okRes);
            Assert.IsTrue(okRes.completed);
            using (JsonDocument okDoc = JsonDocument.Parse(okRes.user_output))
            {
                Assert.AreEqual("victim-1", okDoc.RootElement.GetProperty("job_id").GetString());
                Assert.IsTrue(okDoc.RootElement.GetProperty("cancelled").GetBoolean());
            }

            Assert.IsTrue(targetJob.cancellationtokensource.IsCancellationRequested);
        }

        [TestMethod]
        public async Task MkdirCpMvRmPlugins_ManageFilesAndDirectoriesEndToEnd()
        {
            // Arrange
            string root = Path.Combine(Path.GetTempPath(), $"athena_fs_{Guid.NewGuid():N}");
            string createdDir = Path.Combine(root, "sub");
            string fileA = Path.Combine(createdDir, "a.txt");
            string fileCopied = Path.Combine(createdDir, "b.txt");
            string fileMoved = Path.Combine(createdDir, "c.txt");

            var (mkdirPlugin, mkdirMm) = LoadPlugin("mkdir");
            var (cpPlugin, cpMm) = LoadPlugin("cp");
            var (mvPlugin, mvMm) = LoadPlugin("mv");
            var (rmPlugin, rmMm) = LoadPlugin("rm");

            try
            {
                // mkdir
                using var mkdirJob = MakeJob("mkdir", new Dictionary<string, string> { ["path"] = createdDir });
                await mkdirPlugin.Execute(mkdirJob);
                Assert.IsTrue(Directory.Exists(createdDir));
                TaskResponse? mkdirRes = JsonSerializer.Deserialize<TaskResponse>(mkdirMm.GetRecentOutput());
                Assert.IsNotNull(mkdirRes);
                Assert.IsTrue(mkdirRes.completed);
                using (JsonDocument mkdirDoc = JsonDocument.Parse(mkdirRes.user_output))
                {
                    Assert.AreEqual(Path.GetFullPath(createdDir), mkdirDoc.RootElement.GetProperty("path").GetString());
                    Assert.IsTrue(mkdirDoc.RootElement.GetProperty("created").GetBoolean());
                }

                // cp file
                File.WriteAllText(fileA, "hello-cp");
                using var cpJob = MakeJob("cp", new Dictionary<string, string>
                {
                    ["source"] = fileA,
                    ["destination"] = fileCopied,
                });
                await cpPlugin.Execute(cpJob);
                Assert.IsTrue(File.Exists(fileCopied));
                Assert.AreEqual("hello-cp", File.ReadAllText(fileCopied));
                TaskResponse? cpRes = JsonSerializer.Deserialize<TaskResponse>(cpMm.GetRecentOutput());
                Assert.IsNotNull(cpRes);
                Assert.IsTrue(cpRes.completed);
                using (JsonDocument cpDoc = JsonDocument.Parse(cpRes.user_output))
                {
                    Assert.AreEqual(fileA, cpDoc.RootElement.GetProperty("source").GetString());
                    Assert.AreEqual(fileCopied, cpDoc.RootElement.GetProperty("destination").GetString());
                    Assert.IsTrue(cpDoc.RootElement.GetProperty("copied").GetBoolean());
                }

                // mv file
                using var mvJob = MakeJob("mv", new Dictionary<string, string>
                {
                    ["source"] = fileCopied,
                    ["destination"] = fileMoved,
                });
                await mvPlugin.Execute(mvJob);
                Assert.IsFalse(File.Exists(fileCopied));
                Assert.IsTrue(File.Exists(fileMoved));
                Assert.AreEqual("hello-cp", File.ReadAllText(fileMoved));
                TaskResponse? mvRes = JsonSerializer.Deserialize<TaskResponse>(mvMm.GetRecentOutput());
                Assert.IsNotNull(mvRes);
                Assert.IsTrue(mvRes.completed);
                using (JsonDocument mvDoc = JsonDocument.Parse(mvRes.user_output))
                {
                    Assert.AreEqual(fileCopied, mvDoc.RootElement.GetProperty("source").GetString());
                    Assert.AreEqual(fileMoved, mvDoc.RootElement.GetProperty("destination").GetString());
                    Assert.IsTrue(mvDoc.RootElement.GetProperty("moved").GetBoolean());
                }

                // rm file
                using var rmFileJob = MakeJob("rm", new Dictionary<string, string> { ["path"] = fileMoved });
                await rmPlugin.Execute(rmFileJob);
                Assert.IsFalse(File.Exists(fileMoved));
                FileDeletedTaskResponse? rmRes = JsonSerializer.Deserialize<FileDeletedTaskResponse>(rmMm.GetRecentOutput());
                Assert.IsNotNull(rmRes);
                Assert.IsTrue(rmRes.completed);
                Assert.AreEqual(1, rmRes.removed_files.Count);
                Assert.AreEqual(Path.GetFullPath(fileMoved), rmRes.removed_files[0].path);
                Assert.IsFalse(string.IsNullOrEmpty(rmRes.removed_files[0].host));
                using (JsonDocument rmDoc = JsonDocument.Parse(rmRes.user_output))
                {
                    Assert.AreEqual(Path.GetFullPath(fileMoved), rmDoc.RootElement.GetProperty("path").GetString());
                    Assert.AreEqual(rmRes.removed_files[0].host, rmDoc.RootElement.GetProperty("host").GetString());
                    Assert.IsTrue(rmDoc.RootElement.GetProperty("removed").GetBoolean());
                }

                // rm directory recursively
                using var rmDirJob = MakeJob("rm", new Dictionary<string, string> { ["path"] = root });
                await rmPlugin.Execute(rmDirJob);
                Assert.IsFalse(Directory.Exists(root));
                FileDeletedTaskResponse? rmDirRes = JsonSerializer.Deserialize<FileDeletedTaskResponse>(rmMm.GetRecentOutput());
                Assert.IsNotNull(rmDirRes);
                Assert.IsTrue(rmDirRes.completed);
                Assert.AreEqual(1, rmDirRes.removed_files.Count);
                using (JsonDocument rmDirDoc = JsonDocument.Parse(rmDirRes.user_output))
                {
                    Assert.AreEqual(Path.GetFullPath(root), rmDirDoc.RootElement.GetProperty("path").GetString());
                    Assert.IsTrue(rmDirDoc.RootElement.GetProperty("removed").GetBoolean());
                }
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task CdPlugin_ChangesWorkingDirectoryAndErrorsOnMissingParameter()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("cd");
            string originalDir = Directory.GetCurrentDirectory();
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_cd_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                // Valid cd
                using var cdJob = MakeJob("cd", new Dictionary<string, string> { ["path"] = tempDir });
                await plugin.Execute(cdJob);
                TaskResponse? okRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(okRes);
                Assert.IsTrue(okRes.completed);
                Assert.AreEqual(Path.GetFullPath(tempDir), Path.GetFullPath(Directory.GetCurrentDirectory()));
                using (JsonDocument cdDoc = JsonDocument.Parse(okRes.user_output))
                {
                    Assert.AreEqual(Path.GetFullPath(Directory.GetCurrentDirectory()), Path.GetFullPath(cdDoc.RootElement.GetProperty("path").GetString()!));
                }

                // Missing parameter
                using var missingJob = MakeJob("cd", new Dictionary<string, string>());
                await plugin.Execute(missingJob);
                TaskResponse? errRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(errRes);
                Assert.AreEqual("error", errRes.status);
                using (JsonDocument errDoc = JsonDocument.Parse(errRes.user_output))
                {
                    Assert.AreEqual("Missing path parameter", errDoc.RootElement.GetProperty("error").GetString());
                    Assert.AreEqual("invalid_arguments", errDoc.RootElement.GetProperty("code").GetString());
                }
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task CatPlugin_ReturnsExactFileContentsAndCompletes()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("cat");
            string tempFile = Path.GetTempFileName();
            const string expectedContents = "I could not bring myself to fight my Father's brother, Poseidon, quaking with anger at you, still enraged";

            try
            {
                File.WriteAllText(tempFile, expectedContents);
                long expectedBytes = new FileInfo(tempFile).Length;
                using var job = MakeJob("cat", new Dictionary<string, string> { ["path"] = tempFile });

                // Act
                await plugin.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);

                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                JsonElement root = doc.RootElement;
                Assert.AreEqual(tempFile, root.GetProperty("path").GetString());
                Assert.AreEqual(expectedContents, root.GetProperty("content").GetString());
                Assert.AreEqual(expectedBytes, root.GetProperty("bytes").GetInt64());
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
        }
    }
}
