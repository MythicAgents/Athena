using System.Text.Json;
using Agent.Managers;
using Agent.Utilities;
using Microsoft.Win32.SafeHandles;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class TaskManagerTests
    {
        private sealed class FakeAssemblyManager : IAssemblyManager
        {
            private readonly Dictionary<string, IPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);

            public bool LoadPluginResult { get; set; } = true;
            public bool LoadAssemblyResult { get; set; } = true;
            public string? LastLoadedPluginName { get; private set; }
            public byte[]? LastLoadedPluginBytes { get; private set; }
            public byte[]? LastLoadedAssemblyBytes { get; private set; }

            public void Register(string name, IPlugin plugin) => _plugins[name] = plugin;

            public bool LoadAssemblyAsync(string task_id, byte[] buf)
            {
                LastLoadedAssemblyBytes = buf;
                return LoadAssemblyResult;
            }

            public bool LoadPluginAsync(string task_id, string pluginName, byte[] buf)
            {
                LastLoadedPluginName = pluginName;
                LastLoadedPluginBytes = buf;
                return LoadPluginResult;
            }

            public bool TryGetPlugin<T>(string name, out T? plugin) where T : IPlugin
            {
                if (_plugins.TryGetValue(name, out IPlugin? found) && found is T typed)
                {
                    plugin = typed;
                    return true;
                }

                plugin = default;
                return false;
            }
        }

        private sealed class FakeTokenManager : ITokenManager
        {
            public List<(IPlugin Plugin, ServerJob Job)> ImpersonatedRuns { get; } = new();
            public List<(IFilePlugin Plugin, ServerJob Job, ServerTaskingResponse Response)> ImpersonatedFileHandles { get; } = new();
            public List<(IInteractivePlugin Plugin, ServerJob Job, InteractMessage Message)> ImpersonatedInteractiveHandles { get; } = new();
            public bool ThrowOnImpersonated { get; set; }

            public int getIntegrity() => 2;
            public TokenTaskResponse AddToken(SafeAccessTokenHandle hToken, CreateToken tokenOptions, string task_id) => throw new NotImplementedException();
            public bool Impersonate(int i) => throw new NotImplementedException();
            public bool Revert() => throw new NotImplementedException();
            public string List(ServerJob job) => throw new NotImplementedException();
            public SafeAccessTokenHandle GetImpersonationContext(int id) => throw new NotImplementedException();

            public void RunTaskImpersonated(IPlugin plug, ServerJob job)
            {
                if (ThrowOnImpersonated)
                {
                    throw new UnauthorizedAccessException("Token denied");
                }

                ImpersonatedRuns.Add((plug, job));
            }

            public void HandleFilePluginImpersonated(IFilePlugin plug, ServerJob job, ServerTaskingResponse response)
            {
                if (ThrowOnImpersonated)
                {
                    throw new UnauthorizedAccessException("File token denied");
                }

                ImpersonatedFileHandles.Add((plug, job, response));
            }

            public void HandleInteractivePluginImpersonated(IInteractivePlugin plug, ServerJob job, InteractMessage message)
            {
                if (ThrowOnImpersonated)
                {
                    throw new UnauthorizedAccessException("Interactive token denied");
                }

                ImpersonatedInteractiveHandles.Add((plug, job, message));
            }
        }

        private sealed class FakePlugin : IPlugin
        {
            private readonly Func<ServerJob, Task> _handler;
            public string Name { get; }

            public FakePlugin(string name, Func<ServerJob, Task> handler)
            {
                Name = name;
                _handler = handler;
            }

            public Task Execute(ServerJob job) => _handler(job);
        }

        private sealed class FakeFilePlugin : IFilePlugin
        {
            private readonly Func<ServerTaskingResponse, Task> _onNext;
            public string Name { get; }

            public FakeFilePlugin(string name, Func<ServerTaskingResponse, Task> onNext)
            {
                Name = name;
                _onNext = onNext;
            }

            public Task Execute(ServerJob job) => Task.CompletedTask;
            public Task HandleNextMessage(ServerTaskingResponse response) => _onNext(response);
        }

        private sealed class FakeForwarderPlugin : IForwarderPlugin
        {
            private readonly Func<DelegateMessage, Task> _onForward;
            public string Name { get; }

            public FakeForwarderPlugin(string name, Func<DelegateMessage, Task> onForward)
            {
                Name = name;
                _onForward = onForward;
            }

            public Task Execute(ServerJob job) => Task.CompletedTask;
            public Task ForwardDelegate(DelegateMessage dm) => _onForward(dm);
        }

        private sealed class FakeInteractivePlugin : IInteractivePlugin
        {
            private readonly Action<InteractMessage> _onInteract;
            public string Name { get; }

            public FakeInteractivePlugin(string name, Action<InteractMessage> onInteract)
            {
                Name = name;
                _onInteract = onInteract;
            }

            public Task Execute(ServerJob job) => Task.CompletedTask;
            public void Interact(InteractMessage message) => _onInteract(message);
        }

        private static async Task<List<string>> WaitForSingleResponseAsync(MessageManager mm, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (mm.HasResponses())
                {
                    return mm.GetTaskResponses();
                }

                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    await mm.WaitForResponsesAsync(remaining, CancellationToken.None);
                }
            }

            return mm.GetTaskResponses();
        }

        [TestMethod]
        public async Task StartTaskAsync_LoadPluginSuccess_EmitsLoadTaskResponseAndCompletesJob()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager { LoadPluginResult = true };
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());
            byte[] payload = { 0x4D, 0x5A, 0x90, 0x00 };

            var job = new ServerJob(new ServerTask
            {
                id = "load-1",
                command = "load",
                parameters = JsonSerializer.Serialize(new LoadCommand
                {
                    command = "cat",
                    asm = Misc.Base64Encode(payload),
                }),
            });

            // Act
            await tm.StartTaskAsync(job);

            // Assert
            Assert.AreEqual("cat", asm.LastLoadedPluginName);
            CollectionAssert.AreEqual(payload, asm.LastLoadedPluginBytes);
            Assert.IsFalse(mm.TryGetJob("load-1", out _));

            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            LoadTaskResponse? parsed = JsonSerializer.Deserialize<LoadTaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.IsTrue(parsed.completed);
            using (JsonDocument outputDoc = JsonDocument.Parse(parsed.user_output))
            {
                Assert.AreEqual("cat", outputDoc.RootElement.GetProperty("command").GetString());
                Assert.IsTrue(outputDoc.RootElement.GetProperty("loaded").GetBoolean());
            }
            Assert.AreEqual(1, parsed.commands.Count);
            Assert.AreEqual("add", parsed.commands[0].action);
            Assert.AreEqual("cat", parsed.commands[0].cmd);
        }

        [TestMethod]
        public async Task StartTaskAsync_LoadPluginFailure_EmitsErrorResponseWithEmptyCommands()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager { LoadPluginResult = false };
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());

            var job = new ServerJob(new ServerTask
            {
                id = "load-fail",
                command = "load",
                parameters = JsonSerializer.Serialize(new LoadCommand
                {
                    command = "broken",
                    asm = Misc.Base64Encode(new byte[] { 1, 2, 3 }),
                }),
            });

            // Act
            await tm.StartTaskAsync(job);

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            LoadTaskResponse? parsed = JsonSerializer.Deserialize<LoadTaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);
            using (JsonDocument outputDoc = JsonDocument.Parse(parsed.user_output))
            {
                Assert.AreEqual("broken", outputDoc.RootElement.GetProperty("command").GetString());
                Assert.IsFalse(outputDoc.RootElement.GetProperty("loaded").GetBoolean());
                StringAssert.Contains(outputDoc.RootElement.GetProperty("error").GetString(), "Failed to load plugin broken");
            }
            Assert.AreEqual(0, parsed.commands.Count);
        }

        [TestMethod]
        [DataRow("", "Error loading plugin")]
        [DataRow("{\"command\":\"cat\",\"asm\":\"\"}", "Invalid load parameters.")]
        [DataRow("{\"command\":\"cat\",\"asm\":\"!!!not-base64!!!\"}", "Empty or invalid plugin payload.")]
        public async Task StartTaskAsync_LoadPluginInvalidParameters_EmitsErrorAndCompletesJob(string parameters, string expectedSubstring)
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());
            var job = new ServerJob(new ServerTask { id = "load-bad", command = "load", parameters = parameters });

            // Act
            await tm.StartTaskAsync(job);

            // Assert
            Assert.IsFalse(mm.TryGetJob("load-bad", out _));
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);
            using JsonDocument errDoc = JsonDocument.Parse(parsed.user_output);
            StringAssert.Contains(errDoc.RootElement.GetProperty("error").GetString(), expectedSubstring);
        }

        [TestMethod]
        public async Task StartTaskAsync_DuplicatePluginLoad_EmitsSingleLoadErrorResponseWithSpecificReason()
        {
            // Arrange
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            var asm = new AssemblyManager(mm, logger, new TestAgentConfig(), new TestTokenManager(), new TestSpawner(), new PythonManager());
            var tm = new TaskManager(logger, asm, mm, new FakeTokenManager());
            byte[] catBytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "cat.dll"));
            string loadParams = JsonSerializer.Serialize(new LoadCommand
            {
                command = "cat",
                asm = Misc.Base64Encode(catBytes),
            });

            // Act
            await tm.StartTaskAsync(new ServerJob(new ServerTask { id = "load-cat-1", command = "load", parameters = loadParams }));
            _ = mm.GetTaskResponses();
            await tm.StartTaskAsync(new ServerJob(new ServerTask { id = "load-cat-2", command = "load", parameters = loadParams }));

            // Assert
            Assert.IsFalse(mm.TryGetJob("load-cat-2", out _));
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            LoadTaskResponse? parsed = JsonSerializer.Deserialize<LoadTaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);
            Assert.AreEqual(0, parsed.commands.Count);
            using JsonDocument outputDoc = JsonDocument.Parse(parsed.user_output);
            Assert.AreEqual("cat", outputDoc.RootElement.GetProperty("command").GetString());
            Assert.IsFalse(outputDoc.RootElement.GetProperty("loaded").GetBoolean());
            Assert.AreEqual("Plugin already loaded.", outputDoc.RootElement.GetProperty("error").GetString());
        }

        [TestMethod]
        public async Task StartTaskAsync_LoadAssembly_DecodesPayloadAndCompletesJob()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());
            byte[] payload = { 0xDE, 0xAD, 0xBE, 0xEF };

            var job = new ServerJob(new ServerTask
            {
                id = "la-1",
                command = "load-assembly",
                parameters = JsonSerializer.Serialize(new LoadCommand { asm = Misc.Base64Encode(payload) }),
            });

            // Act
            await tm.StartTaskAsync(job);

            // Assert
            CollectionAssert.AreEqual(payload, asm.LastLoadedAssemblyBytes);
            Assert.IsFalse(mm.TryGetJob("la-1", out _));
        }

        [TestMethod]
        public async Task StartTaskAsync_LoadAssemblyInvalidPayload_EmitsError()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());
            var job = new ServerJob(new ServerTask
            {
                id = "la-bad",
                command = "load-assembly",
                parameters = JsonSerializer.Serialize(new LoadCommand { asm = "not_valid_base64@@@" }),
            });

            // Act
            await tm.StartTaskAsync(job);

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);
            using JsonDocument errDoc = JsonDocument.Parse(parsed.user_output);
            Assert.AreEqual("Empty or invalid assembly payload.", errDoc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("invalid_payload", errDoc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task StartTaskAsync_MissingPlugin_EmitsPluginNotFoundError()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());
            var job = new ServerJob(new ServerTask { id = "missing-1", command = "nonexistent", parameters = string.Empty });

            // Act
            await tm.StartTaskAsync(job);
            List<string> responses = await WaitForSingleResponseAsync(mm, TimeSpan.FromSeconds(5));

            // Assert
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);
            using JsonDocument errDoc = JsonDocument.Parse(parsed.user_output);
            Assert.AreEqual("Plugin not found. Please load it.", errDoc.RootElement.GetProperty("error").GetString());
        }

        [TestMethod]
        public async Task StartTaskAsync_PluginThrows_CapturesExceptionAsErrorResponse()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            asm.Register("boom", new FakePlugin("boom", _ => throw new InvalidOperationException("Exploded")));
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());
            var job = new ServerJob(new ServerTask { id = "boom-1", command = "boom", parameters = string.Empty });

            // Act
            await tm.StartTaskAsync(job);
            List<string> responses = await WaitForSingleResponseAsync(mm, TimeSpan.FromSeconds(5));

            // Assert
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);
            using JsonDocument errDoc = JsonDocument.Parse(parsed.user_output);
            StringAssert.Contains(errDoc.RootElement.GetProperty("error").GetString(), "Exploded");
            Assert.AreEqual("execution_error", errDoc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task StartTaskAsync_WithToken_DispatchesViaTokenManagerImpersonation()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var plugin = new FakePlugin("whoami", _ => Task.CompletedTask);
            asm.Register("whoami", plugin);
            var tokenManager = new FakeTokenManager();
            var tm = new TaskManager(new TestLogger(), asm, mm, tokenManager);
            var job = new ServerJob(new ServerTask { id = "imp-1", command = "whoami", token = 7, parameters = string.Empty });

            // Act
            await tm.StartTaskAsync(job);

            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (tokenManager.ImpersonatedRuns.Count == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            // Assert
            Assert.AreEqual(1, tokenManager.ImpersonatedRuns.Count);
            Assert.AreSame(plugin, tokenManager.ImpersonatedRuns[0].Plugin);
            Assert.AreEqual("imp-1", tokenManager.ImpersonatedRuns[0].Job.task.id);
        }

        [TestMethod]
        public async Task HandleServerResponses_RoutesDirectAndImpersonatedFilePlugins()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var receivedDirect = new List<ServerTaskingResponse>();
            var filePlugin = new FakeFilePlugin("download", r =>
            {
                receivedDirect.Add(r);
                return Task.CompletedTask;
            });
            asm.Register("download", filePlugin);

            var tokenManager = new FakeTokenManager();
            var tm = new TaskManager(new TestLogger(), asm, mm, tokenManager);

            mm.AddJob(new ServerJob(new ServerTask { id = "dl-direct", command = "download", token = 0 }));
            mm.AddJob(new ServerJob(new ServerTask { id = "dl-imp", command = "download", token = 3 }));

            var serverResponses = new List<ServerTaskingResponse>
            {
                new ServerTaskingResponse { task_id = "dl-direct", status = "success", file_id = "f1" },
                new ServerTaskingResponse { task_id = "dl-imp", status = "success", file_id = "f2" },
                new ServerTaskingResponse { task_id = "unknown-job", status = "success" },
            };

            // Act
            await tm.HandleServerResponses(serverResponses);

            // Assert
            Assert.AreEqual(1, receivedDirect.Count);
            Assert.AreEqual("f1", receivedDirect[0].file_id);
            Assert.AreEqual(1, tokenManager.ImpersonatedFileHandles.Count);
            Assert.AreEqual("f2", tokenManager.ImpersonatedFileHandles[0].Response.file_id);
        }

        [TestMethod]
        public async Task HandleDelegateResponses_RoutesToMatchingForwarderPlugin()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var forwarded = new List<DelegateMessage>();
            asm.Register("smb", new FakeForwarderPlugin("smb", dm =>
            {
                forwarded.Add(dm);
                return Task.CompletedTask;
            }));
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());

            var delegates = new List<DelegateMessage>
            {
                new DelegateMessage { c2_profile = "smb", uuid = "child-1", message = "payload-1" },
                new DelegateMessage { c2_profile = "unloaded", uuid = "child-2", message = "ignored" },
            };

            // Act
            await tm.HandleDelegateResponses(delegates);

            // Assert
            Assert.AreEqual(1, forwarded.Count);
            Assert.AreEqual("child-1", forwarded[0].uuid);
            Assert.AreEqual("payload-1", forwarded[0].message);
        }

        [TestMethod]
        public async Task HandleDelegateResponses_ResolvesP2pPrefixedForwarderPluginForC2Profile()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var forwarded = new List<DelegateMessage>();
            asm.Register("p2p-smb", new FakeForwarderPlugin("p2p-smb", dm =>
            {
                forwarded.Add(dm);
                return Task.CompletedTask;
            }));
            var tm = new TaskManager(new TestLogger(), asm, mm, new FakeTokenManager());

            var delegates = new List<DelegateMessage>
            {
                new DelegateMessage { c2_profile = "smb", uuid = "child-p2p", message = "payload-p2p" },
            };

            // Act
            await tm.HandleDelegateResponses(delegates);

            // Assert
            Assert.AreEqual(1, forwarded.Count);
            Assert.AreEqual("child-p2p", forwarded[0].uuid);
            Assert.AreEqual("payload-p2p", forwarded[0].message);
        }

        [TestMethod]
        public async Task HandleInteractiveResponses_RoutesDirectAndImpersonated()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var asm = new FakeAssemblyManager();
            var directMessages = new List<InteractMessage>();
            asm.Register("interactive-shell", new FakeInteractivePlugin("interactive-shell", msg => directMessages.Add(msg)));

            var tokenManager = new FakeTokenManager();
            var tm = new TaskManager(new TestLogger(), asm, mm, tokenManager);

            mm.AddJob(new ServerJob(new ServerTask { id = "sh-1", command = "interactive-shell", token = 0 }));
            mm.AddJob(new ServerJob(new ServerTask { id = "sh-2", command = "interactive-shell", token = 5 }));

            // Act
            await tm.HandleInteractiveResponses(new List<InteractMessage>
            {
                new InteractMessage { task_id = "sh-1", data = "ZGlyZWN0" },
                new InteractMessage { task_id = "sh-2", data = "aW1w" },
            });

            // Assert
            Assert.AreEqual(1, directMessages.Count);
            Assert.AreEqual("ZGlyZWN0", directMessages[0].data);
            Assert.AreEqual(1, tokenManager.ImpersonatedInteractiveHandles.Count);
            Assert.AreEqual("aW1w", tokenManager.ImpersonatedInteractiveHandles[0].Message.data);
        }
    }
}
