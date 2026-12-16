using System.Text.Json;
using ls;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class LsTests
    {
        private static (IPlugin Plugin, TestMessageManager MessageManager) CreateHarness()
        {
            var mm = new TestMessageManager();
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("ls");
            Assert.IsNotNull(loaded, "Failed to load ls plugin.");
            return (loaded, mm);
        }

        private static ServerJob MakeLsJob(string parameters, string taskId = "123")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "ls",
                token = 0,
                parameters = parameters,
            });
        }

        [TestMethod]
        public async Task Execute_ExistingDirectory_ReturnsFilesSubdirectoriesAndParentPath()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string parentDir = Path.Combine(Path.GetTempPath(), $"athena_ls_{Guid.NewGuid():N}");
            string childDir = Path.Combine(parentDir, "child");
            string subFolder = Path.Combine(childDir, "nested");
            Directory.CreateDirectory(subFolder);
            string sampleFile = Path.Combine(childDir, "alpha.txt");
            File.WriteAllText(sampleFile, "hello");

            try
            {
                using var job = MakeLsJob(JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["path"] = childDir,
                }));

                // Act
                await plugin.Execute(job);
                FileBrowserTaskResponse? response = JsonSerializer.Deserialize<FileBrowserTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.IsNotNull(response.file_browser);
                Assert.AreEqual(parentDir, response.file_browser.parent_path);
                Assert.AreEqual("child", response.file_browser.name);

                string[] names = response.file_browser.files.Select(f => f.name).ToArray();
                CollectionAssert.Contains(names, "alpha.txt");
                CollectionAssert.Contains(names, "nested");
                Assert.IsTrue(response.file_browser.files.Single(f => f.name == "alpha.txt").is_file);
                Assert.IsFalse(response.file_browser.files.Single(f => f.name == "nested").is_file);
            }
            finally
            {
                if (Directory.Exists(parentDir))
                {
                    Directory.Delete(parentDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task Execute_NonExistentDirectory_ReturnsFailedFileBrowserResponse()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string missingDir = Path.Combine(Path.GetTempPath(), $"athena_ls_missing_{Guid.NewGuid():N}");
            using var job = MakeLsJob(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["path"] = missingDir,
            }));

            // Act
            await plugin.Execute(job);
            FileBrowserTaskResponse? response = JsonSerializer.Deserialize<FileBrowserTaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Assert.AreEqual("error", response.status);
            Assert.AreEqual("Path doesn't exist!", response.user_output);
            Assert.IsNull(response.file_browser);
        }

        [TestMethod]
        public async Task Execute_InvalidJsonParameters_ReturnsError()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            using var job = MakeLsJob("{not valid json");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            StringAssert.Contains(response.user_output, "Failed to parse arguments");
        }

        [TestMethod]
        public void LsArgs_Validate_DefaultsEmptyPathAndCombinesFile()
        {
            // Arrange
            var emptyPathArgs = new LsArgs { path = string.Empty, file = string.Empty };
            var combinedArgs = new LsArgs { path = "/tmp/root", file = "sub" };

            // Act & Assert
            Assert.IsTrue(emptyPathArgs.Validate());
            Assert.AreEqual(Directory.GetCurrentDirectory(), emptyPathArgs.path);

            Assert.IsTrue(combinedArgs.Validate());
            Assert.AreEqual(Path.Combine("/tmp/root", "sub"), combinedArgs.path);
        }
    }
}
