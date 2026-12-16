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
            using var jobA = new ServerJob(new ServerTask { id = "j-1", command = "sleep" });
            using var jobB = new ServerJob(new ServerTask { id = "j-2", command = "tail" });
            mm.AddJob(jobA);
            mm.AddJob(jobB);
            using var listJob = MakeJob("jobs", new Dictionary<string, string>(), taskId: "list-1");

            // Act
            await plugin.Execute(listJob);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Dictionary<string, string>? jobs = JsonSerializer.Deserialize<Dictionary<string, string>>(response.user_output);
            Assert.IsNotNull(jobs);
            Assert.AreEqual(2, jobs.Count);
            Assert.AreEqual("sleep", jobs["j-1"]);
            Assert.AreEqual("tail", jobs["j-2"]);
        }

        [TestMethod]
        public async Task JobKillPlugin_CancelsExistingJobAndErrorsOnMissingOrUnknownId()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("jobkill");
            using var targetJob = new ServerJob(new ServerTask { id = "victim-1", command = "tail" });
            mm.AddJob(targetJob);

            // Missing id
            using var missingIdJob = MakeJob("jobkill", new Dictionary<string, string>(), taskId: "jk-1");
            await plugin.Execute(missingIdJob);
            TaskResponse? missingRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingRes);
            Assert.AreEqual("error", missingRes.status);
            Assert.AreEqual("Missing job id.", missingRes.user_output);

            // Unknown id
            using var unknownIdJob = MakeJob("jobkill", new Dictionary<string, string> { ["id"] = "nope" }, taskId: "jk-2");
            await plugin.Execute(unknownIdJob);
            TaskResponse? unknownRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unknownRes);
            Assert.AreEqual("error", unknownRes.status);
            Assert.AreEqual("Job not found.", unknownRes.user_output);

            // Valid id
            using var killJob = MakeJob("jobkill", new Dictionary<string, string> { ["id"] = "victim-1" }, taskId: "jk-3");
            await plugin.Execute(killJob);
            TaskResponse? okRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(okRes);
            Assert.IsTrue(okRes.completed);
            Assert.AreEqual("Cancellation request sent.", okRes.user_output);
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

                // rm file
                using var rmFileJob = MakeJob("rm", new Dictionary<string, string> { ["path"] = fileMoved });
                await rmPlugin.Execute(rmFileJob);
                Assert.IsFalse(File.Exists(fileMoved));
                TaskResponse? rmRes = JsonSerializer.Deserialize<TaskResponse>(rmMm.GetRecentOutput());
                Assert.IsNotNull(rmRes);
                Assert.IsTrue(rmRes.completed);

                // rm directory recursively
                using var rmDirJob = MakeJob("rm", new Dictionary<string, string> { ["path"] = root });
                await rmPlugin.Execute(rmDirJob);
                Assert.IsFalse(Directory.Exists(root));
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

                // Missing parameter
                using var missingJob = MakeJob("cd", new Dictionary<string, string>());
                await plugin.Execute(missingJob);
                TaskResponse? errRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(errRes);
                Assert.AreEqual("error", errRes.status);
                Assert.AreEqual("Missing path parameter", errRes.user_output);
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
    }
}
