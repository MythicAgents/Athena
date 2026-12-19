using System.Text.Json;
using Agent.Managers;

namespace Agent.Tests.AssemblyTests
{
    [TestClass]
    public sealed class AssemblyManagerTests
    {
        private static string GetBuiltAssemblyPath(string assemblyFileName)
        {
            string path = Path.Combine(AppContext.BaseDirectory, assemblyFileName);
            Assert.IsTrue(File.Exists(path), $"Expected referenced assembly at {path}");
            return path;
        }

        private static (AssemblyManager Manager, MessageManager MessageManager) CreateManager()
        {
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            var manager = new AssemblyManager(mm, logger, new TestAgentConfig(), new TestTokenManager(), new TestSpawner(), new PythonManager());
            return (manager, mm);
        }

        [TestMethod]
        public void LoadAssemblyAsync_ValidAssembly_ReturnsTrueAndWritesLoadedResponse()
        {
            // Arrange
            var (manager, mm) = CreateManager();
            byte[] assemblyBytes = File.ReadAllBytes(GetBuiltAssemblyPath("cat.dll"));

            // Act
            bool result = manager.LoadAssemblyAsync("task-1", assemblyBytes);

            // Assert
            Assert.IsTrue(result);
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("task-1", parsed.task_id);
            using (JsonDocument doc = JsonDocument.Parse(parsed.user_output))
            {
                Assert.IsTrue(doc.RootElement.GetProperty("loaded").GetBoolean());
            }
            Assert.IsTrue(parsed.completed);
        }

        [TestMethod]
        public void LoadAssemblyAsync_EmptyBuffer_ReturnsFalseAndWritesErrorResponse()
        {
            // Arrange
            var (manager, mm) = CreateManager();

            // Act
            bool result = manager.LoadAssemblyAsync("task-empty", Array.Empty<byte>());

            // Assert
            Assert.IsFalse(result);
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            using (JsonDocument doc = JsonDocument.Parse(parsed.user_output))
            {
                Assert.AreEqual("Assembly buffer is empty.", doc.RootElement.GetProperty("error").GetString());
            }
            Assert.IsTrue(parsed.completed);
        }

        [TestMethod]
        public void LoadAssemblyAsync_CorruptBytes_ReturnsFalseAndWritesErrorResponse()
        {
            // Arrange
            var (manager, mm) = CreateManager();

            // Act
            bool result = manager.LoadAssemblyAsync("task-bad", new byte[] { 0x01, 0x02, 0x03, 0x04 });

            // Assert
            Assert.IsFalse(result);
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);
            using JsonDocument errDoc = JsonDocument.Parse(parsed.user_output);
            Assert.IsFalse(string.IsNullOrWhiteSpace(errDoc.RootElement.GetProperty("error").GetString()));
            Assert.AreEqual("load_error", errDoc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public void LoadPluginAsync_ValidPlugin_LoadsAndRejectsDuplicateLoad()
        {
            // Arrange
            var (manager, mm) = CreateManager();
            byte[] pluginBytes = File.ReadAllBytes(GetBuiltAssemblyPath("cat.dll"));

            // Act
            bool firstLoad = manager.LoadPluginAsync("task-1", "cat", pluginBytes, out string? firstError);
            bool duplicateLoad = manager.LoadPluginAsync("task-2", "cat", pluginBytes, out string? duplicateError);

            // Assert
            Assert.IsTrue(firstLoad);
            Assert.IsNull(firstError);
            Assert.IsFalse(duplicateLoad);
            Assert.AreEqual("Plugin already loaded.", duplicateError);
            Assert.IsTrue(manager.TryGetPlugin("cat", out IPlugin? plugin));
            Assert.IsNotNull(plugin);
            Assert.AreEqual("cat", plugin.Name);
            Assert.AreEqual(0, mm.GetTaskResponses().Count);
        }

        [TestMethod]
        public void LoadPluginAsync_InvalidInputs_ReturnsFalse()
        {
            // Arrange
            var (manager, _) = CreateManager();

            // Act & Assert
            Assert.IsFalse(manager.LoadPluginAsync("t1", string.Empty, new byte[] { 1, 2, 3 }));
            Assert.IsFalse(manager.LoadPluginAsync("t2", "cat", Array.Empty<byte>()));
            Assert.IsFalse(manager.LoadPluginAsync("t3", "cat", new byte[] { 0xFF, 0xEE, 0xDD }));
        }

        [TestMethod]
        public void TryGetPlugin_GenericInterfaceLookup_MatchesImplementedInterfaceAndRejectsMismatch()
        {
            // Arrange
            var (manager, _) = CreateManager();
            byte[] downloadBytes = File.ReadAllBytes(GetBuiltAssemblyPath("download.dll"));
            Assert.IsTrue(manager.LoadPluginAsync("t-dl", "download", downloadBytes));

            // Act & Assert
            Assert.IsTrue(manager.TryGetPlugin<IFilePlugin>("download", out IFilePlugin? filePlugin));
            Assert.IsNotNull(filePlugin);
            Assert.AreEqual("download", filePlugin.Name);

            Assert.IsFalse(manager.TryGetPlugin<IProxyPlugin>("download", out IProxyPlugin? proxyPlugin));
            Assert.IsNull(proxyPlugin);
        }

        [TestMethod]
        public void TryGetPlugin_NonExistentPlugin_ReturnsFalseAndNull()
        {
            // Arrange
            var (manager, _) = CreateManager();

            // Act
            bool result = manager.TryGetPlugin("NonExistentPlugin", out IPlugin? actualPlugin);

            // Assert
            Assert.IsFalse(result);
            Assert.IsNull(actualPlugin);
        }
    }
}
