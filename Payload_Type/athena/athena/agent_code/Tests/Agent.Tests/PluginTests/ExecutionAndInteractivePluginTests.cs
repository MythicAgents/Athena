using System.Text.Json;
using Agent.Managers;
using Agent.Utilities;
using Microsoft.Win32.SafeHandles;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class ExecutionAndInteractivePluginTests
    {
        private sealed class FakeSpawner : ISpawner
        {
            public bool SpawnResult { get; set; } = true;
            public SpawnOptions? LastOptions { get; private set; }

            public Task<bool> Spawn(SpawnOptions opts)
            {
                LastOptions = opts;
                return Task.FromResult(SpawnResult);
            }

            public bool TryGetHandle(string task_id, out SafeProcessHandle? handle)
            {
                handle = null;
                return false;
            }
        }

        private static ServerJob MakeJob(string command, object parameters, string taskId = "exec-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        [TestMethod]
        public async Task EchoPlugin_SendsReadyMessageAndEchoesInteractiveInput()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("echo");
            Assert.IsNotNull(loaded, "Failed to load echo plugin.");
            var echo = (IInteractivePlugin)loaded;
            using var job = MakeJob("echo", new Dictionary<string, string>(), taskId: "echo-1");

            // Act
            await echo.Execute(job);
            echo.Interact(new InteractMessage
            {
                task_id = "echo-1",
                data = Misc.Base64Encode("ping-echo"),
                message_type = InteractiveMessageType.Input,
            });

            GetTasking? agentPayload = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());

            // Assert
            Assert.IsNotNull(agentPayload?.interactive);
            Assert.AreEqual(2, agentPayload.interactive.Count);
            Assert.AreEqual("Ready to echo", Misc.Base64Decode(agentPayload.interactive[0].data));
            Assert.AreEqual("ping-echo", Misc.Base64Decode(agentPayload.interactive[1].data));
        }

        [TestMethod]
        public async Task ShellPlugin_ExecutesCommandAndExitsCleanlyViaInteract()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("shell");
            Assert.IsNotNull(loaded, "Failed to load shell plugin.");
            var shell = (IInteractivePlugin)loaded;
            using var job = MakeJob("shell", new Dictionary<string, string>(), taskId: "sh-1");

            try
            {
                // Act
                await shell.Execute(job);
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = Misc.Base64Encode("echo ATHENA_SHELL_OK"),
                    message_type = InteractiveMessageType.Input,
                });

                string accumulated = string.Empty;
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < deadline && !accumulated.Contains("ATHENA_SHELL_OK", StringComparison.Ordinal))
                {
                    if (mm.HasResponses())
                    {
                        GetTasking? gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                        if (gt?.interactive is not null)
                        {
                            foreach (InteractMessage msg in gt.interactive)
                            {
                                accumulated += Misc.Base64Decode(msg.data);
                            }
                        }
                    }
                    else
                    {
                        await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
                    }
                }

                // Assert
                StringAssert.Contains(accumulated, "ATHENA_SHELL_OK");
            }
            finally
            {
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = string.Empty,
                    message_type = InteractiveMessageType.Exit,
                });
            }
        }

        [TestMethod]
        public async Task ExecPlugin_MapsSpawnOptionsAndHandlesSuccessFailureAndValidation()
        {
            // Arrange
            var mm = new TestMessageManager();
            var spawner = new FakeSpawner { SpawnResult = true };
            var loader = new PluginLoader(mm) { spawner = spawner };
            IPlugin? exec = loader.LoadPluginFromDisk("exec");
            Assert.IsNotNull(exec, "Failed to load exec plugin.");

            // Success
            using var okJob = MakeJob("exec", new Dictionary<string, object>
            {
                ["commandline"] = "notepad.exe test.txt",
                ["parent"] = 1234,
                ["spoofedcommandline"] = "notepad.exe",
                ["output"] = true,
                ["suspended"] = true,
            }, taskId: "ex-1");
            await exec.Execute(okJob);
            TaskResponse? okResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(okResp);
            Assert.AreEqual("Process Spawned", okResp.user_output);
            Assert.IsNotNull(spawner.LastOptions);
            Assert.AreEqual("notepad.exe test.txt", spawner.LastOptions.commandline);
            Assert.AreEqual(1234, spawner.LastOptions.parent);
            Assert.AreEqual("notepad.exe", spawner.LastOptions.spoofedcommandline);
            Assert.IsTrue(spawner.LastOptions.output);
            Assert.IsTrue(spawner.LastOptions.suspended);

            // Spawn failure
            spawner.SpawnResult = false;
            await exec.Execute(okJob);
            TaskResponse? failResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(failResp);
            Assert.AreEqual("error", failResp.status);
            Assert.AreEqual("Failed to spawn process.", failResp.user_output);

            // Missing commandline
            using var missingJob = MakeJob("exec", new Dictionary<string, object>(), taskId: "ex-2");
            await exec.Execute(missingJob);
            TaskResponse? missingResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingResp);
            Assert.AreEqual("error", missingResp.status);
            Assert.AreEqual("Missing commandline", missingResp.user_output);

            // Malformed JSON
            using var badJob = new ServerJob(new ServerTask { id = "ex-3", command = "exec", parameters = "{bad" });
            await exec.Execute(badJob);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);
        }

        [TestMethod]
        public async Task ExecuteAssemblyPlugin_ValidatesParametersBase64AndStdOutBusyGuard()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("execute-assembly");
            Assert.IsNotNull(plugin, "Failed to load execute-assembly plugin.");

            // Missing asm
            using var missingAsm = MakeJob("execute-assembly", new Dictionary<string, string> { ["arguments"] = "" }, taskId: "ea-1");
            await plugin.Execute(missingAsm);
            TaskResponse? r1 = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
            Assert.IsNotNull(r1);
            Assert.AreEqual("error", r1.status);
            Assert.AreEqual("Missing Assembly Bytes", r1.user_output);

            // Invalid base64
            using var badB64 = MakeJob("execute-assembly", new Dictionary<string, string> { ["asm"] = "!!!bad!!!" }, taskId: "ea-2");
            await plugin.Execute(badB64);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
            Assert.IsNotNull(r2);
            Assert.AreEqual("error", r2.status);
            Assert.AreEqual("Invalid base64 assembly bytes.", r2.user_output);

            // StdOut already captured
            Assert.IsTrue(mm.CaptureStdOut("other-task"));
            try
            {
                using var busyJob = MakeJob("execute-assembly", new Dictionary<string, string> { ["asm"] = Misc.Base64Encode("abc") }, taskId: "ea-3");
                await plugin.Execute(busyJob);
                TaskResponse? r3 = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
                Assert.IsNotNull(r3);
                Assert.AreEqual("error", r3.status);
                Assert.AreEqual("Something already has StdOut captured", r3.user_output);
            }
            finally
            {
                mm.ReleaseStdOut();
            }
        }

        [TestMethod]
        public async Task ExecuteModulePlugin_HandlesUnloadedModuleUploadKickoffAndChunkErrors()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("execute-module");
            Assert.IsNotNull(loaded, "Failed to load execute-module plugin.");
            var modPlugin = (IFilePlugin)loaded;

            // Missing module name
            using var noName = MakeJob("execute-module", new Dictionary<string, string>(), taskId: "em-1");
            await modPlugin.Execute(noName);
            TaskResponse? r1 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r1);
            Assert.AreEqual("error", r1.status);

            // Unloaded module without file
            using var unloaded = MakeJob("execute-module", new Dictionary<string, string> { ["name"] = "notloaded" }, taskId: "em-2");
            await modPlugin.Execute(unloaded);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r2);
            Assert.AreEqual("error", r2.status);
            Assert.AreEqual("Module not loaded.", r2.user_output);

            // Start module upload
            using var uploadStart = MakeJob("execute-module", new Dictionary<string, string>
            {
                ["name"] = "sample-mod",
                ["file"] = "file-mod-1",
                ["entrypoint"] = "Run",
            }, taskId: "em-3");
            await modPlugin.Execute(uploadStart);
            UploadTaskResponse? init = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(init?.upload);
            Assert.AreEqual("file-mod-1", init.upload.file_id);
            Assert.AreEqual(1, init.upload.chunk_num);

            // Unknown task in HandleNextMessage
            await modPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "missing", total_chunks = 1, chunk_num = 1 });
            TaskResponse? r3 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r3);
            Assert.AreEqual("error", r3.status);
            Assert.AreEqual("Failed to get job", r3.user_output);

            // Empty chunk data
            await modPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "em-3", total_chunks = 1, chunk_num = 1, chunk_data = "" });
            TaskResponse? r4 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r4);
            Assert.AreEqual("error", r4.status);
            Assert.AreEqual("No chunk data received.", r4.user_output);
        }

        [TestMethod]
        public async Task KillPlugin_ValidatesMissingTargetAndHandlesUnknownProcessName()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("kill");
            Assert.IsNotNull(plugin, "Failed to load kill plugin.");

            // Nonexistent process name
            using var missingProc = MakeJob("kill", new Dictionary<string, object>
            {
                ["name"] = $"athena_no_such_proc_{Guid.NewGuid():N}",
            }, taskId: "k-1");
            await plugin.Execute(missingProc);
            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreEqual("No processes found.", resp.user_output);
        }

        [TestMethod]
        public async Task SshPlugin_ValidatesRequiredConnectionParameters()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ssh");
            Assert.IsNotNull(plugin, "Failed to load ssh plugin.");

            using var incomplete = MakeJob("ssh", new Dictionary<string, string>
            {
                ["hostname"] = "127.0.0.1",
                ["username"] = "alice",
            }, taskId: "ssh-1");
            await plugin.Execute(incomplete);
            TaskResponse? r1 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r1);
            Assert.AreEqual("error", r1.status);
            StringAssert.Contains(r1.user_output, "Invalid parameters");

            using var malformed = new ServerJob(new ServerTask { id = "ssh-2", command = "ssh", parameters = "{bad" });
            await plugin.Execute(malformed);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r2);
            Assert.AreEqual("error", r2.status);
        }
    }
}
