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
    }
}
