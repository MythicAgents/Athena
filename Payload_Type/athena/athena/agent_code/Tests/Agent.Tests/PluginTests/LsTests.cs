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

                Assert.IsFalse(string.IsNullOrWhiteSpace(response.user_output));
                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                JsonElement root = doc.RootElement;
                Assert.IsFalse(string.IsNullOrWhiteSpace(root.GetProperty("host").GetString()));
                Assert.AreEqual(childDir, root.GetProperty("path").GetString());
                Assert.AreEqual("child", root.GetProperty("name").GetString());
                Assert.AreEqual(parentDir, root.GetProperty("parent_path").GetString());
                Assert.IsFalse(root.GetProperty("is_file").GetBoolean());
                Assert.AreEqual(0L, root.GetProperty("size").GetInt64());
                Assert.AreEqual(JsonValueKind.Object, root.GetProperty("permissions").ValueKind);

                JsonElement files = root.GetProperty("files");
                Assert.AreEqual(JsonValueKind.Array, files.ValueKind);
                Assert.AreEqual(2, files.GetArrayLength());

                JsonElement alphaEntry = files.EnumerateArray().Single(e => e.GetProperty("name").GetString() == "alpha.txt");
                Assert.IsTrue(alphaEntry.GetProperty("is_file").GetBoolean());
                Assert.AreEqual(5L, alphaEntry.GetProperty("size").GetInt64());
                Assert.IsTrue(alphaEntry.GetProperty("modify_time").GetUInt64() > 0);
                Assert.IsTrue(alphaEntry.GetProperty("access_time").GetUInt64() > 0);
                Assert.AreEqual(JsonValueKind.Object, alphaEntry.GetProperty("permissions").ValueKind);

                JsonElement nestedEntry = files.EnumerateArray().Single(e => e.GetProperty("name").GetString() == "nested");
                Assert.IsFalse(nestedEntry.GetProperty("is_file").GetBoolean());
                Assert.AreEqual(0L, nestedEntry.GetProperty("size").GetInt64());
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
        public async Task Execute_SingleFile_ReturnsFileBrowserAndStructuredJson()
        {
            // Arrange
            var (plugin, mm) = CreateHarness();
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ls_file_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string sampleFile = Path.Combine(tempDir, "single.txt");
            File.WriteAllText(sampleFile, "hello world");

            try
            {
                using var job = MakeLsJob(JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["path"] = sampleFile,
                }));

                // Act
                await plugin.Execute(job);
                FileBrowserTaskResponse? response = JsonSerializer.Deserialize<FileBrowserTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.IsNotNull(response.file_browser);
                Assert.IsTrue(response.file_browser.is_file);
                Assert.AreEqual("single.txt", response.file_browser.name);
                Assert.AreEqual(tempDir, response.file_browser.parent_path);
                Assert.AreEqual(11L, response.file_browser.size);
                Assert.AreEqual(0, response.file_browser.files.Count);

                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                JsonElement root = doc.RootElement;
                Assert.AreEqual(sampleFile, root.GetProperty("path").GetString());
                Assert.AreEqual("single.txt", root.GetProperty("name").GetString());
                Assert.AreEqual(tempDir, root.GetProperty("parent_path").GetString());
                Assert.IsTrue(root.GetProperty("is_file").GetBoolean());
                Assert.AreEqual(11L, root.GetProperty("size").GetInt64());
                Assert.AreEqual(0, root.GetProperty("files").GetArrayLength());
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
            Assert.IsNull(response.file_browser);

            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual("Path doesn't exist!", doc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("not_found", doc.RootElement.GetProperty("code").GetString());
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

            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            StringAssert.Contains(doc.RootElement.GetProperty("error").GetString(), "Failed to parse arguments");
            Assert.AreEqual("invalid_arguments", doc.RootElement.GetProperty("code").GetString());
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
