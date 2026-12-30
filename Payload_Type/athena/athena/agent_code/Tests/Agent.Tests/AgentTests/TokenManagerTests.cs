extern alias LinuxManagers;
extern alias WindowsManagers;

using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using LinuxTokenManager = LinuxManagers::Agent.Managers.TokenManager;
using WindowsTokenManager = WindowsManagers::Agent.Managers.TokenManager;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class TokenManagerTests
    {
        private sealed class RecordingLogger : ILogger
        {
            public List<string> DebugMessages { get; } = new();

            public void SetDebug(bool debug)
            {
            }

            public void Debug(string message) => DebugMessages.Add(message);

            public void Log(string message)
            {
            }
        }

        private sealed class StubPlugin : IPlugin
        {
            private readonly Func<ServerJob, Task> _execute;
            public string Name => "stub";

            public StubPlugin(Func<ServerJob, Task> execute) => _execute = execute;

            public Task Execute(ServerJob job) => _execute(job);
        }

        private sealed class StubFilePlugin : IFilePlugin
        {
            private readonly Func<ServerTaskingResponse, Task> _handle;
            public string Name => "stub-file";

            public StubFilePlugin(Func<ServerTaskingResponse, Task> handle) => _handle = handle;

            public Task Execute(ServerJob job) => Task.CompletedTask;
            public Task HandleNextMessage(ServerTaskingResponse response) => _handle(response);
        }

        private sealed class StubInteractivePlugin : IInteractivePlugin
        {
            private readonly Action<InteractMessage> _interact;
            public string Name => "stub-interactive";

            public StubInteractivePlugin(Action<InteractMessage> interact) => _interact = interact;

            public Task Execute(ServerJob job) => Task.CompletedTask;
            public void Interact(InteractMessage message) => _interact(message);
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        [SupportedOSPlatform("windows")]
        private static extern bool DuplicateHandle(
            IntPtr hSourceProcessHandle,
            SafeAccessTokenHandle hSourceHandle,
            IntPtr hTargetProcessHandle,
            out SafeAccessTokenHandle lpTargetHandle,
            uint dwDesiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
            uint dwOptions);

        private const uint DuplicateSameAccess = 0x00000002;

        [SupportedOSPlatform("windows")]
        private static SafeAccessTokenHandle CreateCurrentProcessTokenDuplicate()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            IntPtr currentProcess = GetCurrentProcess();
            bool ok = DuplicateHandle(
                currentProcess,
                identity.AccessToken,
                currentProcess,
                out SafeAccessTokenHandle duplicate,
                0,
                false,
                DuplicateSameAccess);

            Assert.IsTrue(ok && !duplicate.IsInvalid, $"Failed to duplicate current token: {Marshal.GetLastWin32Error()}");
            return duplicate;
        }

        private static ServerJob CreateJob(string taskId = "task-1", int tokenId = 0)
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "stub",
                token = tokenId,
            });
        }

        [TestMethod]
        [DataRow("alice@corp.local", "", true, @"corp.local\alice")]
        [DataRow("alice", "CORP", true, @"CORP\alice")]
        [DataRow(@"CORP\alice", "OTHER", true, @"CORP\alice")]
        [DataRow("alice", "", true, "alice")]
        [DataRow("@corp.local", "", false, "")]
        [DataRow("alice@", "", false, "")]
        public void Windows_TryFormatUser_HandlesAllInputFormats(string username, string domain, bool expectedValid, string expectedUser)
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows TokenManager test requires Windows.");
                return;
            }

            var options = new CreateToken { username = username, domain = domain };

            bool actualValid = WindowsTokenManager.TryFormatUser(options, out string actualUser);

            Assert.AreEqual(expectedValid, actualValid);
            Assert.AreEqual(expectedUser, actualUser);
        }

        [TestMethod]
        public void Windows_AddToken_And_List_AreInstanceIsolatedAndPreserveMetadata()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows TokenManager test requires Windows.");
                return;
            }

            using var manager1 = new WindowsTokenManager(new RecordingLogger());
            using var manager2 = new WindowsTokenManager(new RecordingLogger());

            SafeAccessTokenHandle h1 = CreateCurrentProcessTokenDuplicate();
            SafeAccessTokenHandle h2 = CreateCurrentProcessTokenDuplicate();

            TokenTaskResponse resp1 = manager1.AddToken(
                h1,
                new CreateToken { name = "primary", username = "alice@corp.local", action = "make" },
                "task-add-1");
            TokenTaskResponse resp2 = manager1.AddToken(
                h2,
                new CreateToken { name = "stolen-proc", username = @"NT AUTHORITY\SYSTEM", action = "steal", process_id = 4242 },
                "task-add-2");

            Assert.IsNull(resp1.status);
            Assert.AreEqual(1, resp1.tokens[0].token_id);
            Assert.AreEqual(@"corp.local\alice", resp1.tokens[0].user);
            Assert.AreEqual(1, resp1.callback_tokens.Count);
            Assert.IsFalse(string.IsNullOrWhiteSpace(resp1.callback_tokens[0].host));

            using (JsonDocument doc2 = JsonDocument.Parse(resp2.user_output))
            {
                Assert.AreEqual("steal", doc2.RootElement.GetProperty("action").GetString());
                Assert.AreEqual(2, doc2.RootElement.GetProperty("token_id").GetInt32());
                Assert.AreEqual(4242, doc2.RootElement.GetProperty("process_id").GetInt32());
                Assert.AreEqual(@"NT AUTHORITY\SYSTEM", doc2.RootElement.GetProperty("user").GetString());
            }

            // Instance 1 lists both tokens in ID order
            using ServerJob listJob1 = CreateJob("list-1");
            TaskResponse? listResp1 = JsonSerializer.Deserialize<TaskResponse>(manager1.List(listJob1));
            Assert.IsNotNull(listResp1);
            List<TokenListItemOutput>? items1 = JsonSerializer.Deserialize<List<TokenListItemOutput>>(listResp1.user_output);
            Assert.IsNotNull(items1);
            Assert.AreEqual(2, items1.Count);
            Assert.AreEqual(1, items1[0].TokenId);
            Assert.AreEqual("primary", items1[0].Name);
            Assert.AreEqual(2, items1[1].TokenId);
            Assert.AreEqual("stolen-proc", items1[1].Name);

            // Instance 2 is completely isolated from Instance 1
            using ServerJob listJob2 = CreateJob("list-2");
            TaskResponse? listResp2 = JsonSerializer.Deserialize<TaskResponse>(manager2.List(listJob2));
            Assert.IsNotNull(listResp2);
            List<TokenListItemOutput>? items2 = JsonSerializer.Deserialize<List<TokenListItemOutput>>(listResp2.user_output);
            Assert.IsNotNull(items2);
            Assert.AreEqual(0, items2.Count);
        }

        [TestMethod]
        public async Task Windows_GetImpersonationContext_ReturnsDuplicateSafeForCallerDisposal()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows TokenManager test requires Windows.");
                return;
            }

            using var manager = new WindowsTokenManager(new RecordingLogger());
            SafeAccessTokenHandle storedHandle = CreateCurrentProcessTokenDuplicate();
            manager.AddToken(storedHandle, new CreateToken { name = "dup-test", username = "bob", domain = "CORP" }, "t1");

            using (SafeAccessTokenHandle callerHandle = manager.GetImpersonationContext(1))
            {
                Assert.IsFalse(callerHandle.IsInvalid);
                Assert.AreNotEqual(storedHandle.DangerousGetHandle(), callerHandle.DangerousGetHandle());
            }

            // Stored token remains valid after caller disposed its duplicate
            Assert.IsFalse(storedHandle.IsClosed);
            bool executed = false;
            var plugin = new StubPlugin(_ =>
            {
                executed = true;
                return Task.CompletedTask;
            });

            using ServerJob job = CreateJob("run-1", tokenId: 1);
            await manager.RunTaskImpersonatedAsync(plugin, job);
            Assert.IsTrue(executed);

            using SafeAccessTokenHandle missing = manager.GetImpersonationContext(999);
            Assert.IsTrue(missing.IsInvalid);

            using SafeAccessTokenHandle nonPositive = manager.GetImpersonationContext(0);
            Assert.IsTrue(nonPositive.IsInvalid);
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public async Task Windows_ImpersonatedExecution_RunsAsyncFileAndInteractivePluginsAndValidatesMissingTokens()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows TokenManager test requires Windows.");
                return;
            }

            var logger = new RecordingLogger();
            using var manager = new WindowsTokenManager(logger);
            SafeAccessTokenHandle handle = CreateCurrentProcessTokenDuplicate();
            manager.AddToken(handle, new CreateToken { name = "exec", username = "carol", domain = "CORP" }, "t1");

            bool taskRan = false;
            var plugin = new StubPlugin(async _ =>
            {
                await Task.Yield();
                taskRan = true;
            });

            bool fileRan = false;
            var filePlugin = new StubFilePlugin(async _ =>
            {
                await Task.Yield();
                fileRan = true;
            });

            bool interactiveRan = false;
            var interactivePlugin = new StubInteractivePlugin(_ => interactiveRan = true);

            using ServerJob validJob = CreateJob("exec-1", tokenId: 1);
            await manager.RunTaskImpersonatedAsync(plugin, validJob);
            await manager.HandleFilePluginImpersonatedAsync(filePlugin, validJob, new ServerTaskingResponse { task_id = "exec-1" });
            manager.HandleInteractivePluginImpersonated(interactivePlugin, validJob, new InteractMessage { task_id = "exec-1" });

            Assert.IsTrue(taskRan);
            Assert.IsTrue(fileRan);
            Assert.IsTrue(interactiveRan);

            using ServerJob missingJob = CreateJob("exec-missing", tokenId: 99);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => manager.RunTaskImpersonatedAsync(plugin, missingJob));
            Assert.IsTrue(logger.DebugMessages.Any(m => m.Contains("99")));
        }

        [TestMethod]
        public async Task Windows_RemoveToken_DefersHandleDisposalUntilInFlightTaskCompletes()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows TokenManager test requires Windows.");
                return;
            }

            using var manager = new WindowsTokenManager(new RecordingLogger());
            SafeAccessTokenHandle handle = CreateCurrentProcessTokenDuplicate();
            manager.AddToken(handle, new CreateToken { name = "inflight", username = "dave", domain = "CORP" }, "t1");

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var plugin = new StubPlugin(async _ =>
            {
                entered.SetResult();
                await release.Task;
            });

            using ServerJob job = CreateJob("inflight-1", tokenId: 1);
            Task runTask = manager.RunTaskImpersonatedAsync(plugin, job);
            await entered.Task;

            // Remove while plugin is mid-flight: removed from dictionary, handle stays open until task exits
            Assert.IsTrue(manager.RemoveToken(1));
            Assert.IsFalse(manager.RemoveToken(1));
            Assert.IsFalse(handle.IsClosed);

            release.SetResult();
            await runTask;

            Assert.IsTrue(handle.IsClosed);
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void Windows_Dispose_ClosesHandlesAndRejectsSubsequentAddToken()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows TokenManager test requires Windows.");
                return;
            }

            var manager = new WindowsTokenManager(new RecordingLogger());
            SafeAccessTokenHandle handle = CreateCurrentProcessTokenDuplicate();
            manager.AddToken(handle, new CreateToken { name = "to-dispose", username = "eve", domain = "CORP" }, "t1");

            manager.Dispose();
            manager.Dispose(); // idempotent

            Assert.IsTrue(handle.IsClosed);

            using SafeAccessTokenHandle extraHandle = CreateCurrentProcessTokenDuplicate();
            Assert.ThrowsException<ObjectDisposedException>(() =>
                manager.AddToken(extraHandle, new CreateToken { username = "eve" }, "t2"));
        }

        [TestMethod]
        public async Task Linux_ImpersonatedMethods_InvokePluginsAndLogExceptions()
        {
            var logger = new RecordingLogger();
            using var manager = new LinuxTokenManager(logger);
            using ServerJob job = CreateJob("lin-run", tokenId: 1);

            bool taskRan = false;
            await manager.RunTaskImpersonatedAsync(new StubPlugin(async _ =>
            {
                await Task.Yield();
                taskRan = true;
            }), job);
            Assert.IsTrue(taskRan);

            bool fileRan = false;
            await manager.HandleFilePluginImpersonatedAsync(
                new StubFilePlugin(async _ =>
                {
                    await Task.Yield();
                    fileRan = true;
                }),
                job,
                new ServerTaskingResponse { task_id = "lin-run" });
            Assert.IsTrue(fileRan);

            bool interactiveRan = false;
            manager.HandleInteractivePluginImpersonated(
                new StubInteractivePlugin(_ => interactiveRan = true),
                job,
                new InteractMessage { task_id = "lin-run" });
            Assert.IsTrue(interactiveRan);

            var failingPlugin = new StubPlugin(_ => throw new InvalidOperationException("linux-boom"));
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => manager.RunTaskImpersonatedAsync(failingPlugin, job));
            Assert.IsTrue(logger.DebugMessages.Any(m => m.Contains("linux-boom")));

            TokenTaskResponse rmResp = manager.RemoveToken(1, "lin-rm");
            Assert.AreEqual("error", rmResp.status);
            StringAssert.Contains(rmResp.user_output, "unsupported_platform");
        }

        [TestMethod]
        public void Windows_RemoveTokenWithTaskId_ReturnsRemovePayloadAndHandlesMissing()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows TokenManager test requires Windows.");
                return;
            }

            using var manager = new WindowsTokenManager(new RecordingLogger());
            SafeAccessTokenHandle handle = CreateCurrentProcessTokenDuplicate();
            manager.AddToken(handle, new CreateToken { name = "to-remove", username = "frank", domain = "CORP" }, "t-add");

            TokenTaskResponse missing = manager.RemoveToken(999, "t-miss");
            Assert.AreEqual("error", missing.status);
            StringAssert.Contains(missing.user_output, "token_not_found");

            TokenTaskResponse nonPositive = manager.RemoveToken(0, "t-zero");
            Assert.AreEqual("error", nonPositive.status);
            StringAssert.Contains(nonPositive.user_output, "token_not_found");

            TokenTaskResponse removed = manager.RemoveToken(1, "t-rm");
            Assert.IsTrue(removed.completed);
            Assert.IsNull(removed.status);
            Assert.IsTrue(handle.IsClosed);
            Assert.AreEqual(1, removed.tokens.Count);
            Assert.AreEqual("remove", removed.tokens[0].action);
            Assert.AreEqual(1, removed.tokens[0].token_id);
            Assert.AreEqual(1, removed.callback_tokens.Count);
            Assert.AreEqual("remove", removed.callback_tokens[0].action);
            Assert.AreEqual(1, removed.callback_tokens[0].token_id);

            using JsonDocument doc = JsonDocument.Parse(removed.user_output);
            Assert.AreEqual("remove", doc.RootElement.GetProperty("action").GetString());
            Assert.AreEqual(1, doc.RootElement.GetProperty("token_id").GetInt32());
            Assert.AreEqual(@"CORP\frank", doc.RootElement.GetProperty("user").GetString());
        }

        [TestMethod]
        public async Task Windows_TokenPlugin_ListAndRemoveActionsWorkEndToEnd()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows token plugin test requires Windows.");
                return;
            }

            var mm = new TestMessageManager();
            using var manager = new WindowsTokenManager(new RecordingLogger());
            manager.AddToken(CreateCurrentProcessTokenDuplicate(), new CreateToken { name = "tok1", username = "u1", domain = "CORP" }, "a1");
            manager.AddToken(CreateCurrentProcessTokenDuplicate(), new CreateToken { name = "tok2", username = "u2", domain = "CORP" }, "a2");

            var tokenAssembly = System.Reflection.Assembly.Load("token, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            Type tokenPluginType = tokenAssembly.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            var plugin = (IPlugin)Activator.CreateInstance(
                tokenPluginType,
                mm,
                new TestAgentConfig(),
                new RecordingLogger(),
                manager,
                new TestSpawner(),
                new Agent.Managers.PythonManager())!;

            using var listJob = new ServerJob(new ServerTask { id = "tl-1", command = "token", parameters = JsonSerializer.Serialize(new Dictionary<string, object> { ["action"] = "list" }) });
            await plugin.Execute(listJob);
            TaskResponse? listResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(listResp);
            Assert.AreEqual(2, JsonSerializer.Deserialize<List<TokenListItemOutput>>(listResp.user_output)!.Count);

            using var removeJob = new ServerJob(new ServerTask { id = "tr-1", command = "token", parameters = JsonSerializer.Serialize(new Dictionary<string, object> { ["action"] = "remove", ["token_id"] = 1 }) });
            await plugin.Execute(removeJob);
            TokenTaskResponse? rmResp = JsonSerializer.Deserialize<TokenTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(rmResp);
            Assert.AreEqual("remove", rmResp.tokens[0].action);
            Assert.AreEqual("remove", rmResp.callback_tokens[0].action);

            using var aliasJob = new ServerJob(new ServerTask { id = "tr-2", command = "token", parameters = JsonSerializer.Serialize(new Dictionary<string, object> { ["action"] = "remove", ["id"] = 2 }) });
            await plugin.Execute(aliasJob);
            TokenTaskResponse? aliasResp = JsonSerializer.Deserialize<TokenTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(aliasResp);
            Assert.AreEqual(2, aliasResp.tokens[0].token_id);

            using var missingJob = new ServerJob(new ServerTask { id = "tr-3", command = "token", parameters = JsonSerializer.Serialize(new Dictionary<string, object> { ["action"] = "remove", ["token_id"] = 2 }) });
            await plugin.Execute(missingJob);
            TaskResponse? missingResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingResp);
            Assert.AreEqual("error", missingResp.status);
            StringAssert.Contains(missingResp.user_output, "token_not_found");
        }
    }
}
