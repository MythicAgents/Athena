using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class TailTests
    {
        private static (IPlugin Plugin, TestMessageManager MessageManager) CreateHarness()
        {
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("tail");
            Assert.IsNotNull(plugin, "Failed to load tail plugin.");
            return (plugin, mm);
        }

        private static ServerJob MakeTailJob(object parameters, string taskId = "tail-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "tail",
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        [TestMethod]
        public async Task Execute_FileWithMoreLinesThanRequested_ReturnsLastNLines()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string tempFile = Path.GetTempFileName();
            File.WriteAllLines(tempFile, new[] { "line1", "line2", "line3", "line4", "line5", "line6" });

            try
            {
                using var job = MakeTailJob(new Dictionary<string, object>
                {
                    ["path"] = tempFile,
                    ["lines"] = 3,
                    ["watch"] = false,
                });

                // Act
                await plugin.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.AreEqual(string.Join(Environment.NewLine, new[] { "line4", "line5", "line6" }), response.user_output);
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
        }

        [TestMethod]
        public async Task Execute_FileWithFewerLinesThanRequested_ReturnsAllLines()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string tempFile = Path.GetTempFileName();
            File.WriteAllLines(tempFile, new[] { "only1", "only2" });

            try
            {
                using var job = MakeTailJob(new Dictionary<string, object>
                {
                    ["path"] = tempFile,
                    ["lines"] = 10,
                    ["watch"] = false,
                });

                // Act
                await plugin.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.AreEqual($"only1{Environment.NewLine}only2", response.user_output);
            }
            finally
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
        }

        [TestMethod]
        public async Task Execute_NonExistentFile_ReturnsValidationError()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string missingPath = Path.Combine(Path.GetTempPath(), $"athena_tail_missing_{Guid.NewGuid():N}.log");
            using var job = MakeTailJob(new Dictionary<string, object>
            {
                ["path"] = missingPath,
                ["lines"] = 5,
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            Assert.AreEqual("File doesn't exist!", response.user_output);
        }

        [TestMethod]
        public async Task Execute_WatchModeCancelled_StopsCleanlyAndReportsCompletion()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string tempFile = Path.GetTempFileName();
            File.WriteAllLines(tempFile, new[] { "initial-1", "initial-2" });

            try
            {
                using var job = MakeTailJob(new Dictionary<string, object>
                {
                    ["path"] = tempFile,
                    ["lines"] = 2,
                    ["watch"] = true,
                });

                // Act
                Task watchTask = plugin.Execute(job);
                job.cancellationtokensource.Cancel();
                await watchTask.WaitAsync(TimeSpan.FromSeconds(5));

                TaskResponse? final = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(final);
                Assert.IsTrue(final.completed);
                Assert.AreEqual("Stopped watching file.", final.user_output);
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
