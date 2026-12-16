using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class CatTests
    {
        private static (IPlugin Plugin, TestMessageManager MessageManager) CreateHarness()
        {
            var mm = new TestMessageManager();
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("cat");
            Assert.IsNotNull(loaded, "Failed to load cat plugin.");
            return (loaded, mm);
        }

        private static ServerJob MakeCatJob(Dictionary<string, string> parameters, string taskId = "1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "cat",
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        [TestMethod]
        public async Task Execute_FileExists_ReturnsExactContentsAndCompletes()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string tempFile = Path.GetTempFileName();
            const string expectedContents = "I could not bring myself to fight my Father's brother, Poseidon, quaking with anger at you, still enraged";

            try
            {
                File.WriteAllText(tempFile, expectedContents);
                using var job = MakeCatJob(new Dictionary<string, string> { ["path"] = tempFile });

                // Act
                await plugin.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.AreEqual("1", response.task_id);
                Assert.IsTrue(response.completed);
                Assert.AreEqual(expectedContents, response.user_output);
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
        public async Task Execute_FileNotFound_ReturnsError()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string missingFile = Path.Combine(Path.GetTempPath(), $"athena_cat_missing_{Guid.NewGuid():N}.txt");
            using var job = MakeCatJob(new Dictionary<string, string> { ["path"] = missingFile });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Assert.AreEqual("error", response.status);
            Assert.AreEqual("File does not exist", response.user_output);
        }

        [TestMethod]
        public async Task Execute_EmptyFile_ReturnsEmptyOutputAndCompletes()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string tempFile = Path.GetTempFileName();

            try
            {
                using var job = MakeCatJob(new Dictionary<string, string> { ["path"] = tempFile });

                // Act
                await plugin.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.AreEqual(string.Empty, response.user_output);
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
        public async Task Execute_MissingPathParameter_ReturnsError()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            using var job = MakeCatJob(new Dictionary<string, string>());

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Assert.AreEqual("error", response.status);
            Assert.AreEqual("Missing path parameter", response.user_output);
        }
    }
}
