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
        public async Task InteractiveEchoPlugin_SendsReadyMessageAndEchoesInteractiveInput()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("interactive-echo");
            Assert.IsNotNull(loaded, "Failed to load interactive-echo plugin.");
            var echo = (IInteractivePlugin)loaded;
            using var job = MakeJob("interactive-echo", new Dictionary<string, string>(), taskId: "echo-1");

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

            // Exit emits Exit interactive message and completes task
            echo.Interact(new InteractMessage
            {
                task_id = "echo-1",
                data = string.Empty,
                message_type = InteractiveMessageType.Exit,
            });

            GetTasking? exitPayload = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
            Assert.IsNotNull(exitPayload?.interactive);
            Assert.AreEqual(1, exitPayload.interactive.Count);
            Assert.AreEqual(InteractiveMessageType.Exit, exitPayload.interactive[0].message_type);
            Assert.IsNotNull(exitPayload.responses);
            Assert.AreEqual(1, exitPayload.responses.Count);
            TaskResponse? exitTaskResp = JsonSerializer.Deserialize<TaskResponse>(exitPayload.responses[0]);
            Assert.IsNotNull(exitTaskResp);
            Assert.IsTrue(exitTaskResp.completed);
            Assert.AreEqual("echo-1", exitTaskResp.task_id);
        }

        [TestMethod]
        public async Task InteractiveShellPlugin_ExecutesCommandAndExitsCleanlyViaInteract()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("interactive-shell");
            Assert.IsNotNull(loaded, "Failed to load interactive-shell plugin.");
            var shell = (IInteractivePlugin)loaded;
            using var job = MakeJob("interactive-shell", new Dictionary<string, string>(), taskId: "sh-1");

            bool exitSent = false;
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

                // Assert interactive output
                StringAssert.Contains(accumulated, "ATHENA_SHELL_OK");

                // Exit and assert ShellExitOutput JSON with completed == true
                exitSent = true;
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = string.Empty,
                    message_type = InteractiveMessageType.Exit,
                });

                TaskResponse? exitResponse = null;
                DateTime exitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < exitDeadline && exitResponse is null)
                {
                    foreach (string raw in mm.GetTaskResponses())
                    {
                        TaskResponse? candidate = JsonSerializer.Deserialize<TaskResponse>(raw);
                        if (candidate is not null && candidate.task_id == "sh-1" && candidate.completed)
                        {
                            exitResponse = candidate;
                            break;
                        }
                    }

                    if (exitResponse is null)
                    {
                        await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
                    }
                }

                Assert.IsNotNull(exitResponse, "Expected completed ShellExitOutput TaskResponse on Exit.");
                Assert.IsTrue(exitResponse.completed);
                using JsonDocument exitDoc = JsonDocument.Parse(exitResponse.user_output);
                Assert.IsFalse(string.IsNullOrEmpty(exitDoc.RootElement.GetProperty("shell").GetString()));
                Assert.IsTrue(exitDoc.RootElement.GetProperty("exited").GetBoolean());
                Assert.IsTrue(exitDoc.RootElement.GetProperty("exit_code").TryGetInt32(out _));
            }
            finally
            {
                if (!exitSent)
                {
                    shell.Interact(new InteractMessage
                    {
                        task_id = "sh-1",
                        data = string.Empty,
                        message_type = InteractiveMessageType.Exit,
                    });
                }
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
            Assert.IsTrue(okResp.completed);
            using (JsonDocument okDoc = JsonDocument.Parse(okResp.user_output))
            {
                Assert.AreEqual("notepad.exe test.txt", okDoc.RootElement.GetProperty("command").GetString());
                Assert.AreEqual("notepad.exe", okDoc.RootElement.GetProperty("spoofed_command").GetString());
                Assert.AreEqual(1234, okDoc.RootElement.GetProperty("parent").GetInt32());
                Assert.IsFalse(okDoc.RootElement.GetProperty("output_captured").GetBoolean());
                Assert.IsTrue(okDoc.RootElement.GetProperty("suspended").GetBoolean());
                Assert.IsTrue(okDoc.RootElement.GetProperty("started").GetBoolean());
            }
            Assert.IsNotNull(spawner.LastOptions);
            Assert.AreEqual("notepad.exe test.txt", spawner.LastOptions.commandline);
            Assert.AreEqual(1234, spawner.LastOptions.parent);
            Assert.AreEqual("notepad.exe", spawner.LastOptions.spoofedcommandline);
            Assert.IsFalse(spawner.LastOptions.output);
            Assert.IsTrue(spawner.LastOptions.suspended);

            // Non-suspended with output capture delegates streaming + completion to ProcessSpawner
            int countBeforeStreaming = mm.taskResponses.Count;
            using var streamJob = MakeJob("exec", new Dictionary<string, object>
            {
                ["commandline"] = "cmd.exe /c echo hi",
                ["output"] = true,
                ["suspended"] = false,
            }, taskId: "ex-stream");
            await exec.Execute(streamJob);
            Assert.IsNotNull(spawner.LastOptions);
            Assert.IsTrue(spawner.LastOptions.output);
            Assert.IsFalse(spawner.LastOptions.suspended);
            Assert.AreEqual(countBeforeStreaming, mm.taskResponses.Count);

            // Spawn failure
            spawner.SpawnResult = false;
            await exec.Execute(okJob);
            TaskResponse? failResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(failResp);
            Assert.AreEqual("error", failResp.status);
            Assert.IsTrue(failResp.completed);
            using (JsonDocument failDoc = JsonDocument.Parse(failResp.user_output))
            {
                Assert.AreEqual("Failed to spawn process.", failDoc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("spawn_failed", failDoc.RootElement.GetProperty("code").GetString());
            }

            // Missing commandline
            using var missingJob = MakeJob("exec", new Dictionary<string, object>(), taskId: "ex-2");
            await exec.Execute(missingJob);
            TaskResponse? missingResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingResp);
            Assert.AreEqual("error", missingResp.status);
            Assert.IsTrue(missingResp.completed);
            using (JsonDocument missingDoc = JsonDocument.Parse(missingResp.user_output))
            {
                Assert.AreEqual("Missing commandline", missingDoc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("invalid_arguments", missingDoc.RootElement.GetProperty("code").GetString());
            }

            // Malformed JSON
            using var badJob = new ServerJob(new ServerTask { id = "ex-3", command = "exec", parameters = "{bad" });
            await exec.Execute(badJob);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);
            Assert.IsTrue(badResp.completed);
            using (JsonDocument badDoc = JsonDocument.Parse(badResp.user_output))
            {
                Assert.AreEqual("invalid_arguments", badDoc.RootElement.GetProperty("code").GetString());
                StringAssert.Contains(badDoc.RootElement.GetProperty("error").GetString(), "Failed to parse arguments");
            }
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
            Assert.IsTrue(r1.completed);
            using (JsonDocument d1 = JsonDocument.Parse(r1.user_output))
            {
                Assert.AreEqual("Missing Assembly Bytes", d1.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("invalid_arguments", d1.RootElement.GetProperty("code").GetString());
            }

            // Invalid base64
            using var badB64 = MakeJob("execute-assembly", new Dictionary<string, string> { ["asm"] = "!!!bad!!!" }, taskId: "ea-2");
            await plugin.Execute(badB64);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
            Assert.IsNotNull(r2);
            Assert.AreEqual("error", r2.status);
            Assert.IsTrue(r2.completed);
            using (JsonDocument d2 = JsonDocument.Parse(r2.user_output))
            {
                Assert.AreEqual("Invalid base64 assembly bytes.", d2.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("invalid_base64", d2.RootElement.GetProperty("code").GetString());
            }

            // StdOut already captured
            Assert.IsTrue(mm.CaptureStdOut("other-task"));
            try
            {
                using var busyJob = MakeJob("execute-assembly", new Dictionary<string, string> { ["asm"] = Misc.Base64Encode("abc") }, taskId: "ea-3");
                await plugin.Execute(busyJob);
                TaskResponse? r3 = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
                Assert.IsNotNull(r3);
                Assert.AreEqual("error", r3.status);
                Assert.IsTrue(r3.completed);
                using (JsonDocument d3 = JsonDocument.Parse(r3.user_output))
                {
                    Assert.AreEqual("Something already has StdOut captured", d3.RootElement.GetProperty("error").GetString());
                    Assert.AreEqual("stdout_busy", d3.RootElement.GetProperty("code").GetString());
                }
            }
            finally
            {
                mm.ReleaseStdOut();
            }
        }

        [TestMethod]
        public async Task DotnetModulePlugin_HandlesUnloadedModuleUploadKickoffAndChunkErrors()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("dotnet-module");
            Assert.IsNotNull(loaded, "Failed to load dotnet-module plugin.");
            var modPlugin = (IFilePlugin)loaded;

            // Missing module name
            using var noName = MakeJob("dotnet-module", new Dictionary<string, string>(), taskId: "em-1");
            await modPlugin.Execute(noName);
            TaskResponse? r1 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r1);
            Assert.AreEqual("error", r1.status);
            Assert.IsTrue(r1.completed);
            using (JsonDocument d1 = JsonDocument.Parse(r1.user_output))
            {
                Assert.AreEqual("invalid_arguments", d1.RootElement.GetProperty("code").GetString());
            }

            // Unloaded module without file
            using var unloaded = MakeJob("dotnet-module", new Dictionary<string, string> { ["name"] = "notloaded" }, taskId: "em-2");
            await modPlugin.Execute(unloaded);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r2);
            Assert.AreEqual("error", r2.status);
            Assert.IsTrue(r2.completed);
            using (JsonDocument d2 = JsonDocument.Parse(r2.user_output))
            {
                Assert.AreEqual("Module not loaded.", d2.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("module_not_loaded", d2.RootElement.GetProperty("code").GetString());
            }

            // Start module upload
            using var uploadStart = MakeJob("dotnet-module", new Dictionary<string, string>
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
            Assert.IsTrue(r3.completed);
            using (JsonDocument d3 = JsonDocument.Parse(r3.user_output))
            {
                Assert.AreEqual("Failed to get job", d3.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("job_not_found", d3.RootElement.GetProperty("code").GetString());
            }

            // Empty chunk data cleans up upload job
            await modPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "em-3", total_chunks = 1, chunk_num = 1, chunk_data = "" });
            TaskResponse? r4 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r4);
            Assert.AreEqual("error", r4.status);
            Assert.IsTrue(r4.completed);
            using (JsonDocument d4 = JsonDocument.Parse(r4.user_output))
            {
                Assert.AreEqual("No chunk data received.", d4.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("missing_chunk_data", d4.RootElement.GetProperty("code").GetString());
            }

            // Subsequent message for em-3 sees cleaned-up job
            await modPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "em-3", total_chunks = 1, chunk_num = 1, chunk_data = Misc.Base64Encode("x") });
            TaskResponse? r5 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r5);
            Assert.AreEqual("error", r5.status);
            Assert.IsTrue(r5.completed);
            using (JsonDocument d5 = JsonDocument.Parse(r5.user_output))
            {
                Assert.AreEqual("job_not_found", d5.RootElement.GetProperty("code").GetString());
            }

            // Failed upload must NOT leave a broken module registered under sample-mod
            using var afterFail = MakeJob("dotnet-module", new Dictionary<string, string> { ["name"] = "sample-mod" }, taskId: "em-4");
            await modPlugin.Execute(afterFail);
            TaskResponse? r6 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r6);
            Assert.AreEqual("error", r6.status);
            Assert.IsTrue(r6.completed);
            using (JsonDocument d6 = JsonDocument.Parse(r6.user_output))
            {
                Assert.AreEqual("module_not_loaded", d6.RootElement.GetProperty("code").GetString());
            }
        }

        [TestMethod]
        public async Task KillPlugin_ValidatesMissingTargetAndHandlesUnknownProcessName()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("kill");
            Assert.IsNotNull(plugin, "Failed to load kill plugin.");

            // Missing target
            using var missingTarget = MakeJob("kill", new Dictionary<string, object>(), taskId: "k-0");
            await plugin.Execute(missingTarget);
            TaskResponse? errResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(errResp);
            Assert.AreEqual("error", errResp.status);
            Assert.IsTrue(errResp.completed);
            using (JsonDocument errDoc = JsonDocument.Parse(errResp.user_output))
            {
                Assert.AreEqual("No ID or name specified.", errDoc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("invalid_arguments", errDoc.RootElement.GetProperty("code").GetString());
            }

            // Nonexistent process name
            string missingName = $"athena_no_such_proc_{Guid.NewGuid():N}";
            using var missingProc = MakeJob("kill", new Dictionary<string, object>
            {
                ["name"] = missingName,
            }, taskId: "k-1");
            await plugin.Execute(missingProc);
            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            using (JsonDocument doc = JsonDocument.Parse(resp.user_output))
            {
                Assert.AreEqual(missingName, doc.RootElement.GetProperty("name").GetString());
                Assert.AreEqual(0, doc.RootElement.GetProperty("matched").GetInt32());
                Assert.AreEqual(0, doc.RootElement.GetProperty("killed").GetInt32());
                Assert.AreEqual(0, doc.RootElement.GetProperty("results").GetArrayLength());
            }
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
            Assert.IsTrue(r1.completed);
            using (JsonDocument d1 = JsonDocument.Parse(r1.user_output))
            {
                StringAssert.Contains(d1.RootElement.GetProperty("error").GetString(), "Invalid parameters");
            }

            using var malformed = new ServerJob(new ServerTask { id = "ssh-2", command = "ssh", parameters = "{bad" });
            await plugin.Execute(malformed);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r2);
            Assert.AreEqual("error", r2.status);
            Assert.IsTrue(r2.completed);
            using (JsonDocument d2 = JsonDocument.Parse(r2.user_output))
            {
                StringAssert.Contains(d2.RootElement.GetProperty("error").GetString(), "Failed to parse parameters");
            }
        }
    }
}
