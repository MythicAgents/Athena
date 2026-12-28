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
        public async Task ShellPlugin_ExecutesCommandAndExitsCleanlyViaInteract()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("shell");
            Assert.IsNotNull(loaded, "Failed to load shell plugin.");
            var shell = (IInteractivePlugin)loaded;
            using var job = MakeJob("shell", new Dictionary<string, string>(), taskId: "sh-1");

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

                // Exit and assert Exit interactive message + empty completed TaskResponse (no JSON in user_output)
                exitSent = true;
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = string.Empty,
                    message_type = InteractiveMessageType.Exit,
                });

                TaskResponse? exitResponse = null;
                InteractMessage? exitInteract = null;
                DateTime exitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < exitDeadline && (exitResponse is null || exitInteract is null))
                {
                    if (mm.HasResponses())
                    {
                        GetTasking? gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                        if (gt?.interactive is not null)
                        {
                            foreach (InteractMessage msg in gt.interactive)
                            {
                                if (msg.task_id == "sh-1" && msg.message_type == InteractiveMessageType.Exit)
                                {
                                    exitInteract = msg;
                                }
                            }
                        }

                        if (gt?.responses is not null)
                        {
                            foreach (string raw in gt.responses)
                            {
                                TaskResponse? candidate = JsonSerializer.Deserialize<TaskResponse>(raw);
                                if (candidate is not null && candidate.task_id == "sh-1" && candidate.completed)
                                {
                                    exitResponse = candidate;
                                }
                            }
                        }
                    }
                    else
                    {
                        await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
                    }
                }

                Assert.IsNotNull(exitInteract, "Expected Exit InteractMessage on shell exit.");
                StringAssert.Contains(Misc.Base64Decode(exitInteract.data), "exited");
                Assert.IsNotNull(exitResponse, "Expected completed TaskResponse on Exit.");
                Assert.IsTrue(exitResponse.completed);
                Assert.AreEqual(string.Empty, exitResponse.user_output);

                // Short-lived process emits stdout Output before Exit interactive message and completes with empty user_output
                string shortCmd = OperatingSystem.IsWindows() ? "hostname.exe" : "hostname";
                using var shortJob = MakeJob("shell", new Dictionary<string, string> { ["shell"] = shortCmd }, taskId: "sh-short");
                await shell.Execute(shortJob);

                var shortInteractive = new List<InteractMessage>();
                TaskResponse? shortComplete = null;
                DateTime shortDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (DateTime.UtcNow < shortDeadline && (shortComplete is null || !shortInteractive.Any(m => m.message_type == InteractiveMessageType.Exit)))
                {
                    if (mm.HasResponses())
                    {
                        GetTasking? gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                        if (gt?.interactive is not null)
                        {
                            shortInteractive.AddRange(gt.interactive.Where(m => m.task_id == "sh-short"));
                        }

                        if (gt?.responses is not null)
                        {
                            foreach (string raw in gt.responses)
                            {
                                TaskResponse? candidate = JsonSerializer.Deserialize<TaskResponse>(raw);
                                if (candidate is not null && candidate.task_id == "sh-short" && candidate.completed)
                                {
                                    shortComplete = candidate;
                                }
                            }
                        }
                    }
                    else
                    {
                        await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
                    }
                }

                int outputIndex = shortInteractive.FindIndex(m => m.message_type == InteractiveMessageType.Output);
                int exitIndex = shortInteractive.FindIndex(m => m.message_type == InteractiveMessageType.Exit);
                Assert.IsTrue(outputIndex >= 0, "Expected stdout Output InteractMessage from short-lived command.");
                Assert.IsTrue(exitIndex > outputIndex, "Expected Exit InteractMessage strictly after stdout Output.");
                StringAssert.Contains(Misc.Base64Decode(shortInteractive[exitIndex].data), "exit code: 0");
                Assert.IsNotNull(shortComplete, "Expected completed TaskResponse for short-lived command.");
                Assert.AreEqual("success", shortComplete.status);
                Assert.AreEqual(string.Empty, shortComplete.user_output);

                // Start failure writes plain-text error (not JSON)
                using var badShellJob = MakeJob("shell", new Dictionary<string, string> { ["shell"] = "nonexistent_athena_shell_binary_12345" }, taskId: "sh-err");
                await shell.Execute(badShellJob);
                TaskResponse? startErr = mm.GetTaskResponses()
                    .Select(r => JsonSerializer.Deserialize<TaskResponse>(r))
                    .FirstOrDefault(r => r is not null && r.task_id == "sh-err");
                Assert.IsNotNull(startErr);
                Assert.IsTrue(startErr.completed);
                Assert.AreEqual("error", startErr.status);
                StringAssert.Contains(startErr.user_output, "Failed to start shell:");
                Assert.IsFalse(startErr.user_output.TrimStart().StartsWith('{'), "Interactive shell start error should be plain text, not JSON.");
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

            // Omitting output defaults to true (captures output when not suspended)
            int countBeforeStreaming = mm.taskResponses.Count;
            using var streamJob = MakeJob("exec", new Dictionary<string, object>
            {
                ["commandline"] = "cmd.exe /c echo hi",
            }, taskId: "ex-stream");
            await exec.Execute(streamJob);
            Assert.IsNotNull(spawner.LastOptions);
            Assert.IsTrue(spawner.LastOptions.output);
            Assert.IsFalse(spawner.LastOptions.suspended);
            Assert.AreEqual(countBeforeStreaming + 1, mm.taskResponses.Count);
            TaskResponse? streamEvResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(streamEvResp);
            Assert.IsFalse(streamEvResp.completed);
            Assert.IsNotNull(streamEvResp.process_response);
            StringAssert.Contains(streamEvResp.process_response["ev"], "cmd.exe /c echo hi");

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
    }
}
