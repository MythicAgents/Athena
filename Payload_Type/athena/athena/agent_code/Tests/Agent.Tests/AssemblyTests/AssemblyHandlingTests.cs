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

        private static (AssemblyManager Manager, MessageManager MessageManager) CreateManager(
            IReadOnlyDictionary<string, PluginFactory>? bakedFactories = null)
        {
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            var manager = new AssemblyManager(
                mm,
                logger,
                new TestAgentConfig(),
                new TestTokenManager(),
                new TestSpawner(),
                new PythonManager(),
                bakedFactories);
            return (manager, mm);
        }

        [TestMethod]
        public void LoadAssembly_ValidAssembly_ReturnsTrueWithoutWritingTaskResponse()
        {
            // Arrange
            var (manager, mm) = CreateManager();
            byte[] assemblyBytes = File.ReadAllBytes(GetBuiltAssemblyPath("cat.dll"));

            // Act
            bool result = manager.LoadAssembly(assemblyBytes, out string? error, out string? errorCode);

            // Assert
            Assert.IsTrue(result);
            Assert.IsNull(error);
            Assert.IsNull(errorCode);
            Assert.AreEqual(0, mm.GetTaskResponses().Count);
        }

        [TestMethod]
        public void LoadAssembly_CorruptBytes_ReturnsFalseWithLoadError()
        {
            // Arrange
            var (manager, _) = CreateManager();

            // Act
            bool result = manager.LoadAssembly(new byte[] { 0x01, 0x02, 0x03, 0x04 }, out string? error, out string? errorCode);

            // Assert
            Assert.IsFalse(result);
            Assert.IsFalse(string.IsNullOrWhiteSpace(error));
            Assert.AreEqual("load_error", errorCode);
        }

        [TestMethod]
        public void LoadAssembly_ContractAssembly_IsRejectedAndDoesNotPoisonLoadContext()
        {
            // Arrange
            var (manager, _) = CreateManager();
            byte[] contractBytes = File.ReadAllBytes(GetBuiltAssemblyPath("Agent.Models.dll"));
            byte[] catBytes = File.ReadAllBytes(GetBuiltAssemblyPath("cat.dll"));

            // Act
            bool contractLoaded = manager.LoadAssembly(contractBytes, out string? error, out string? errorCode);
            bool pluginLoaded = manager.LoadPlugin("cat", catBytes, out string? pluginError);

            // Assert
            Assert.IsFalse(contractLoaded);
            Assert.AreEqual("incompatible_assembly", errorCode);
            StringAssert.Contains(error, "Agent.Models");
            Assert.IsTrue(pluginLoaded, pluginError);
            Assert.IsTrue(manager.TryGetPlugin("cat", out IPlugin? plugin));
            Assert.IsNotNull(plugin);
        }

        [TestMethod]
        public void LoadPlugin_ValidPlugin_LoadsAndRejectsDuplicateLoad()
        {
            // Arrange
            var (manager, mm) = CreateManager();
            byte[] pluginBytes = File.ReadAllBytes(GetBuiltAssemblyPath("cat.dll"));

            // Act
            bool firstLoad = manager.LoadPlugin("cat", pluginBytes, out string? firstError);
            bool duplicateLoad = manager.LoadPlugin("cat", pluginBytes, out string? duplicateError);

            // Assert
            Assert.IsTrue(firstLoad);
            Assert.IsNull(firstError);
            Assert.IsFalse(duplicateLoad);
            Assert.AreEqual("Plugin already loaded.", duplicateError);
            Assert.IsTrue(manager.TryGetPlugin("cat", out IPlugin? plugin));
            Assert.AreEqual("cat", plugin.Name);
            Assert.AreEqual(0, mm.GetTaskResponses().Count);
        }

        [TestMethod]
        public void LoadPlugin_AliasDifferentFromPluginName_RegistersBothNamesAndRejectsDuplicate()
        {
            // Arrange
            var (manager, _) = CreateManager();
            byte[] pluginBytes = File.ReadAllBytes(GetBuiltAssemblyPath("cat.dll"));

            // Act
            bool firstLoad = manager.LoadPlugin("cat-alias", pluginBytes, out string? firstError);
            bool duplicateLoad = manager.LoadPlugin("cat-alias", pluginBytes, out string? duplicateError);

            // Assert
            Assert.IsTrue(firstLoad, firstError);
            Assert.IsFalse(duplicateLoad);
            Assert.AreEqual("Plugin already loaded.", duplicateError);
            Assert.IsTrue(manager.TryGetPlugin("cat-alias", out IPlugin? byAlias));
            Assert.IsTrue(manager.TryGetPlugin("cat", out IPlugin? byName));
            Assert.AreSame(byAlias, byName);
        }

        [TestMethod]
        public void TryGetPlugin_GenericInterfaceLookup_MatchesImplementedInterfaceAndRejectsMismatch()
        {
            // Arrange
            var (manager, _) = CreateManager();
            byte[] downloadBytes = File.ReadAllBytes(GetBuiltAssemblyPath("download.dll"));
            Assert.IsTrue(manager.LoadPlugin("download", downloadBytes));

            // Act & Assert
            Assert.IsTrue(manager.TryGetPlugin<IFilePlugin>("download", out IFilePlugin? filePlugin));
            Assert.AreEqual("download", filePlugin.Name);

            Assert.IsFalse(manager.TryGetPlugin<IProxyPlugin>("download", out IProxyPlugin? proxyPlugin));
            Assert.IsNull(proxyPlugin);
        }

        [TestMethod]
        public void TryGetPlugin_BakedRegistryActive_DoesNotFallbackToDiskAssemblyLoad()
        {
            // Arrange: cat.dll exists in AppContext.BaseDirectory, but baked registry is empty
            var (manager, _) = CreateManager(new Dictionary<string, PluginFactory>());

            // Act
            bool found = manager.TryGetPlugin("cat", out IPlugin? plugin);

            // Assert
            Assert.IsFalse(found);
            Assert.IsNull(plugin);
        }

        [TestMethod]
        public async Task TryGetPlugin_BakedPluginFactory_ConcurrentCallsInvokeFactoryOnce()
        {
            // Arrange
            int invocations = 0;
            var factories = new Dictionary<string, PluginFactory>
            {
                ["fake-cmd"] = (_, _, _, _, _, _) =>
                {
                    Interlocked.Increment(ref invocations);
                    Thread.Sleep(25);
                    return new StubPlugin("fake-cmd");
                },
            };
            var (manager, _) = CreateManager(factories);
            const int concurrency = 8;
            using var gate = new ManualResetEventSlim(false);

            // Act
            Task<IPlugin?>[] tasks = Enumerable.Range(0, concurrency)
                .Select(_ => Task.Run(() =>
                {
                    gate.Wait();
                    return manager.TryGetPlugin("fake-cmd", out IPlugin? p) ? p : null;
                }))
                .ToArray();
            gate.Set();
            IPlugin?[] plugins = await Task.WhenAll(tasks);

            // Assert
            Assert.AreEqual(1, invocations);
            Assert.IsNotNull(plugins[0]);
            foreach (IPlugin? p in plugins)
            {
                Assert.AreSame(plugins[0], p);
            }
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
                Assert.IsTrue(manager.LoadAssembly(bytes), $"Failed to load {dll}");
                Assert.IsTrue(manager.LoadAssembly(bytes), $"Failed idempotent reload of {dll}");
            }

            byte[] pluginBytes = File.ReadAllBytes(GetBuiltAssemblyPath("python-exec.dll"));
            Assert.IsTrue(manager.LoadPlugin("python-exec", pluginBytes, out string? loadError), loadError);
            Assert.IsTrue(manager.TryGetPlugin("python-exec", out IPlugin? plugin));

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
