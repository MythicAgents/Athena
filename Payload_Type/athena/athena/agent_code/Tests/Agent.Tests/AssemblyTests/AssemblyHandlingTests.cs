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

        [TestMethod]
        public void TryGetPlugin_BakedPluginFactory_CreatesOnceAndCachesInstance()
        {
            // Arrange
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            int invocations = 0;
            var factories = new Dictionary<string, Func<IMessageManager, IAgentConfig, ILogger, ITokenManager, ISpawner, IPythonManager, IPlugin>>
            {
                ["fake-cmd"] = (_, _, _, _, _, _) =>
                {
                    invocations++;
                    return new StubPlugin("fake-cmd");
                },
            };
            var manager = new AssemblyManager(mm, logger, new TestAgentConfig(), new TestTokenManager(), new TestSpawner(), new PythonManager(), factories);

            // Act
            bool firstFound = manager.TryGetPlugin("fake-cmd", out IPlugin? firstPlugin);
            bool secondFound = manager.TryGetPlugin("fake-cmd", out IPlugin? secondPlugin);

            // Assert
            Assert.IsTrue(firstFound);
            Assert.IsTrue(secondFound);
            Assert.IsNotNull(firstPlugin);
            Assert.AreSame(firstPlugin, secondPlugin);
            Assert.AreEqual(1, invocations);
        }

        [TestMethod]
        public void LazyPythonManager_WhenUnloaded_ReturnsUnavailableAndResolvesLazilyOnceAvailable()
        {
            // Arrange
            var lazy = new LazyPythonManager();
            var stub = new StubPythonManager();
            bool available = false;
            int resolveCalls = 0;
            lazy.SetResolver(() =>
            {
                resolveCalls++;
                return available ? stub : null;
            });

            // Act & Assert (before runtime loaded)
            Assert.IsFalse(lazy.LoadPyLib(new byte[] { 1, 2, 3 }));
            Assert.IsFalse(lazy.ClearPyLib());
            StringAssert.Contains(lazy.ExecuteScript("print(1)", Array.Empty<string>()), "not bundled");

            // Act & Assert (after runtime dynamically loaded)
            available = true;
            Assert.IsTrue(lazy.LoadPyLib(new byte[] { 1, 2, 3 }));
            Assert.AreEqual("ok", lazy.ExecuteScript("print(1)", Array.Empty<string>()));
            Assert.AreEqual("ok", lazy.ExecuteScriptAsync(Array.Empty<string>(), "print(2)").GetAwaiter().GetResult());
            Assert.IsTrue(lazy.ClearPyLib());
            Assert.AreEqual(4, resolveCalls); // 3 failed attempts + 1 cached success
        }

        [TestMethod]
        public async Task HotLoadedPythonExec_WithLazyPythonManager_LoadsRuntimeAndExecutesScript()
        {
            // Arrange
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            var lazyPython = new LazyPythonManager();
            var manager = new AssemblyManager(mm, logger, new TestAgentConfig(), new TestTokenManager(), new TestSpawner(), lazyPython);
            lazyPython.SetResolver(() => manager.TryCreateLoadedService<IPythonManager>());

            string[] runtimeDlls =
            {
                "System.CodeDom.dll",
                "Microsoft.Scripting.Metadata.dll",
                "Microsoft.Scripting.dll",
                "Microsoft.Dynamic.dll",
                "IronPython.dll",
                "IronPython.Modules.dll",
                "Agent.Managers.Python.dll",
            };

            // Act: load runtime libraries (and load once more to verify idempotent deduplication)
            foreach (string dll in runtimeDlls)
            {
                byte[] bytes = File.ReadAllBytes(GetBuiltAssemblyPath(dll));
                Assert.IsTrue(manager.LoadAssemblyAsync($"load-{dll}", bytes), $"Failed to load {dll}");
                Assert.IsTrue(manager.LoadAssemblyAsync($"reload-{dll}", bytes), $"Failed idempotent reload of {dll}");
            }

            byte[] pluginBytes = File.ReadAllBytes(GetBuiltAssemblyPath("python-exec.dll"));
            Assert.IsTrue(manager.LoadPluginAsync("load-pyexec", "python-exec", pluginBytes, out string? loadError), loadError);
            Assert.IsTrue(manager.TryGetPlugin("python-exec", out IPlugin? plugin));
            Assert.IsNotNull(plugin);

            mm.GetTaskResponses(); // clear load-assembly responses
            string scriptB64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("print('hotloaded-ok')"));
            var job = new ServerJob(new ServerTask
            {
                id = "py-exec-1",
                command = "python-exec",
                parameters = JsonSerializer.Serialize(new Dictionary<string, string> { ["file"] = scriptB64, ["args"] = "" }),
            });
            await plugin.Execute(job);

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreNotEqual("error", parsed.status, $"Unexpected error: {parsed.user_output}");
            using JsonDocument doc = JsonDocument.Parse(parsed.user_output);
            StringAssert.Contains(doc.RootElement.GetProperty("output").GetString(), "hotloaded-ok");
        }

        private sealed class StubPlugin : IPlugin
        {
            public string Name { get; }
            public StubPlugin(string name) => Name = name;
            public Task Execute(ServerJob job) => Task.CompletedTask;
        }

        private sealed class StubPythonManager : IPythonManager
        {
            public bool LoadPyLib(byte[] bytes) => bytes.Length > 0;
            public Task<string> ExecuteScriptAsync(string[] args, string script) => Task.FromResult("ok");
            public string ExecuteScript(string script, string[] args) => "ok";
            public bool ClearPyLib() => true;
        }
    }
}
