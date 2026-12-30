using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Agent.Managers;
using Agent.ShellInternal;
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
                // Act: LF-terminated arithmetic command proves LF->CR normalization and execution (not mere input echo)
                await shell.Execute(job);
                string execCmd = OperatingSystem.IsWindows() ? "set /a 4000+242\n" : "echo $((4000+242))\n";
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = Misc.Base64Encode(execCmd),
                    message_type = InteractiveMessageType.Input,
                });

                string accumulated = await WaitForInteractiveTextAsync(mm, "sh-1", "4242", TimeSpan.FromSeconds(5));
                StringAssert.Contains(accumulated, "4242");

                // Partial input without newline (Mythic None line-ending mode) continues when completed
                string part1 = OperatingSystem.IsWindows() ? "set /a 100+" : "echo $((100+";
                string part2 = OperatingSystem.IsWindows() ? "23\n" : "23))\n";
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = Misc.Base64Encode(part1),
                    message_type = InteractiveMessageType.Input,
                });
                await Task.Delay(100);
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = Misc.Base64Encode(part2),
                    message_type = InteractiveMessageType.Input,
                });
                accumulated += await WaitForInteractiveTextAsync(mm, "sh-1", "123", TimeSpan.FromSeconds(5), accumulated);
                StringAssert.Contains(accumulated, "123");

                // Exit and assert Exit interactive message + empty completed TaskResponse (no JSON in user_output)
                exitSent = true;
                shell.Interact(new InteractMessage
                {
                    task_id = "sh-1",
                    data = string.Empty,
                    message_type = InteractiveMessageType.Exit,
                });

                (List<InteractMessage> exitMsgs, TaskResponse? exitResponse) =
                    await WaitForTaskExitAsync(mm, "sh-1", TimeSpan.FromSeconds(5));
                InteractMessage? exitInteract = exitMsgs.FirstOrDefault(m => m.message_type == InteractiveMessageType.Exit);
                Assert.IsNotNull(exitInteract, "Expected Exit InteractMessage on shell exit.");
                StringAssert.Contains(Misc.Base64Decode(exitInteract.data), "exited");
                Assert.IsNotNull(exitResponse, "Expected completed TaskResponse on Exit.");
                Assert.IsTrue(exitResponse.completed);
                Assert.AreEqual(string.Empty, exitResponse.user_output);

                // Short-lived process emits stdout Output before Exit interactive message and completes with empty user_output
                string shortCmd = OperatingSystem.IsWindows() ? "hostname.exe" : "hostname";
                using var shortJob = MakeJob("shell", new Dictionary<string, string> { ["shell"] = shortCmd }, taskId: "sh-short");
                await shell.Execute(shortJob);

                (List<InteractMessage> shortInteractive, TaskResponse? shortComplete) =
                    await WaitForTaskExitAsync(mm, "sh-short", TimeSpan.FromSeconds(5));
                int outputIndex = shortInteractive.FindIndex(m => m.message_type == InteractiveMessageType.Output);
                int exitIndex = shortInteractive.FindIndex(m => m.message_type == InteractiveMessageType.Exit);
                Assert.IsTrue(outputIndex >= 0, "Expected stdout Output InteractMessage from short-lived command.");
                Assert.IsTrue(exitIndex > outputIndex, "Expected Exit InteractMessage strictly after stdout Output.");
                StringAssert.Contains(Misc.Base64Decode(shortInteractive[exitIndex].data), "exit code: 0");
                Assert.IsNotNull(shortComplete, "Expected completed TaskResponse for short-lived command.");
                Assert.AreEqual("success", shortComplete.status);
                Assert.AreEqual(string.Empty, shortComplete.user_output);

                // job-kill cancellation terminates an active shell session cleanly
                using var cancelJob = MakeJob("shell", new Dictionary<string, string>(), taskId: "sh-cancel");
                await shell.Execute(cancelJob);
                cancelJob.cancellationtokensource.Cancel();

                (List<InteractMessage> cancelMsgs, TaskResponse? cancelComplete) =
                    await WaitForTaskExitAsync(mm, "sh-cancel", TimeSpan.FromSeconds(5));
                Assert.IsTrue(cancelMsgs.Any(m => m.message_type == InteractiveMessageType.Exit), "Expected Exit InteractMessage on job-kill.");
                Assert.IsNotNull(cancelComplete, "Expected completed TaskResponse on job-kill.");
                Assert.IsTrue(cancelComplete.completed);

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
        public void PtyStreamHelpers_NormalizesLineEndingsPreservesUtf8AndParsesCommands()
        {
            // PTY normalizes CRLF and LF to CR without appending a newline
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("echo hi\r"),
                PtyStreamHelpers.NormalizeInput("echo hi\r\n"u8, isPty: true, isWindows: true));
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("echo hi\r"),
                PtyStreamHelpers.NormalizeInput("echo hi\n"u8, isPty: true, isWindows: false));
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("q"),
                PtyStreamHelpers.NormalizeInput("q"u8, isPty: true, isWindows: true));

            // Pipe fallback normalizes line endings to OS convention without appending a newline
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("a\r\nb\r\n"),
                PtyStreamHelpers.NormalizeInput("a\nb\r"u8, isPty: false, isWindows: true));
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("a\nb\n"),
                PtyStreamHelpers.NormalizeInput("a\r\nb\r"u8, isPty: false, isWindows: false));
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes("tab"),
                PtyStreamHelpers.NormalizeInput("tab"u8, isPty: false, isWindows: true));

            // UTF-8 boundary detection across 1/2/3/4-byte sequences
            Assert.AreEqual(1, PtyStreamHelpers.GetCompleteUtf8Length("a"u8));
            byte[] twoByte = Encoding.UTF8.GetBytes("é");
            Assert.AreEqual(0, PtyStreamHelpers.GetCompleteUtf8Length(twoByte.AsSpan(0, 1)));
            Assert.AreEqual(2, PtyStreamHelpers.GetCompleteUtf8Length(twoByte));

            byte[] threeByte = Encoding.UTF8.GetBytes("€");
            Assert.AreEqual(0, PtyStreamHelpers.GetCompleteUtf8Length(threeByte.AsSpan(0, 2)));
            Assert.AreEqual(3, PtyStreamHelpers.GetCompleteUtf8Length(threeByte));

            byte[] fourByte = Encoding.UTF8.GetBytes("a😀");
            Assert.AreEqual(1, PtyStreamHelpers.GetCompleteUtf8Length(fourByte.AsSpan(0, 3)));
            Assert.AreEqual(5, PtyStreamHelpers.GetCompleteUtf8Length(fourByte));

            // Invalid leading byte passes through without stalling
            byte[] invalid = new byte[] { 0xFF, 0x80 };
            Assert.AreEqual(2, PtyStreamHelpers.GetCompleteUtf8Length(invalid));

            // POSIX parsing and Windows quoting
            Assert.AreEqual(0, PtyStreamHelpers.ParsePosixCommandLine("   ").Length);
            CollectionAssert.AreEqual(
                new[] { "/bin/sh", "-c", "echo hi there" },
                PtyStreamHelpers.ParsePosixCommandLine("/bin/sh -c \"echo hi there\""));
            CollectionAssert.AreEqual(
                new[] { "/tmp/my app/sh", "-i" },
                PtyStreamHelpers.ParsePosixCommandLine("/tmp/my\\ app/sh -i"));

            string tempDir = Path.Combine(Path.GetTempPath(), $"athena pty test {Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string tempFile = Path.Combine(tempDir, "my tool.exe");
            try
            {
                File.WriteAllText(tempFile, string.Empty);
                Assert.AreEqual($"\"{tempFile}\"", PtyStreamHelpers.FormatWindowsCommandLine(tempFile));
                Assert.AreEqual("cmd.exe /c whoami", PtyStreamHelpers.FormatWindowsCommandLine("cmd.exe /c whoami"));
                CollectionAssert.AreEqual(new[] { tempFile }, PtyStreamHelpers.ParsePosixCommandLine(tempFile));
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [TestMethod]
        public void ShellArgs_TryParse_ValidatesDefaultsStringsRangesAndErrors()
        {
            Assert.IsTrue(ShellArgs.TryParse("", out ShellArgs emptyArgs, out _));
            Assert.AreEqual(((short)ShellArgs.DefaultCols, (short)ShellArgs.DefaultRows), emptyArgs.ResolveDimensions());

            Assert.IsTrue(ShellArgs.TryParse("""{"shell":"pwsh.exe","cols":"80","rows":"24"}""", out ShellArgs strArgs, out _));
            Assert.AreEqual("pwsh.exe", strArgs.Shell);
            Assert.AreEqual((short)80, strArgs.ResolveDimensions().Cols);
            Assert.AreEqual((short)24, strArgs.ResolveDimensions().Rows);

            Assert.IsFalse(ShellArgs.TryParse("""{"cols":0}""", out _, out _));
            Assert.IsFalse(ShellArgs.TryParse("""{"cols":-5}""", out _, out _));
            Assert.IsFalse(ShellArgs.TryParse("""{"rows":1001}""", out _, out _));
            Assert.IsFalse(ShellArgs.TryParse("{bad-json", out _, out _));
            Assert.IsFalse(ShellArgs.TryParse("null", out _, out _));
        }

        [TestMethod]
        public async Task ShellPlugin_FallsBackOnPtyUnavailable_ForwardsControlKeys_AndRejectsDuplicateTaskId()
        {
            var primary = new FakeShellBackend(isPty: true, throwPtyUnavailable: true);
            var fallback = new FakeShellBackend(isPty: false);
            ShellStartOptions fallbackOptions = default;
            var mm = new MessageManager(new TestLogger());
            Assembly shellAsm = Assembly.Load("shell, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            Type shellPluginType = shellAsm.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
            Func<ShellStartOptions, IShellSessionBackend> primaryFactory = _ => primary;
            Func<ShellStartOptions, IShellSessionBackend> fallbackFactory = opts =>
            {
                fallbackOptions = opts;
                return fallback;
            };
            var plugin = (IInteractivePlugin)Activator.CreateInstance(
                shellPluginType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object?[] { mm, null, primaryFactory, fallbackFactory },
                culture: null)!;

            using var job = MakeJob("shell", new Dictionary<string, string> { ["shell"] = "cmd.exe", ["cols"] = "90", ["rows"] = "25" }, "fb-1");
            await plugin.Execute(job);

            Assert.IsTrue(primary.Disposed);
            Assert.IsTrue(fallback.Started);
            Assert.IsTrue(fallbackOptions.Cols == 90 && fallbackOptions.Rows == 25);

            // Duplicate task ID rejected without affecting active session
            using var dupJob = MakeJob("shell", new Dictionary<string, string> { ["shell"] = "cmd.exe" }, "fb-1");
            await plugin.Execute(dupJob);
            TaskResponse? dupError = mm.GetTaskResponses()
                .Select(r => JsonSerializer.Deserialize<TaskResponse>(r))
                .FirstOrDefault(r => r is not null && r.task_id == "fb-1");
            Assert.IsNotNull(dupError);
            Assert.AreEqual("error", dupError.status);
            StringAssert.Contains(dupError.user_output, "Session already exists");

            // Control keys forwarded as raw bytes
            plugin.Interact(new InteractMessage { task_id = "fb-1", message_type = InteractiveMessageType.CtrlC });
            plugin.Interact(new InteractMessage { task_id = "fb-1", message_type = InteractiveMessageType.Tab });
            plugin.Interact(new InteractMessage { task_id = "fb-1", message_type = InteractiveMessageType.Escape });
            plugin.Interact(new InteractMessage { task_id = "fb-1", message_type = InteractiveMessageType.CtrlD });
            plugin.Interact(new InteractMessage { task_id = "fb-1", message_type = InteractiveMessageType.CtrlZ });
            CollectionAssert.AreEqual(new byte[] { 0x03, 0x09, 0x1B, 0x04, 0x1A }, fallback.WrittenBytes);

            // Input uses pipe line-ending normalization because fallback.IsPty is false
            plugin.Interact(new InteractMessage
            {
                task_id = "fb-1",
                data = Misc.Base64Encode("dir\n"),
                message_type = InteractiveMessageType.Input,
            });
            string expectedNewline = OperatingSystem.IsWindows() ? "dir\r\n" : "dir\n";
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes(expectedNewline),
                fallback.WrittenBytes.Skip(5).ToArray());

            plugin.Interact(new InteractMessage { task_id = "fb-1", message_type = InteractiveMessageType.Exit });
            Assert.IsTrue(fallback.Stopped);
        }

        private sealed class FakeShellBackend : IShellSessionBackend
        {
            private readonly bool _throwPtyUnavailable;

            public int ProcessId => 4242;
            public bool IsPty { get; }
            public bool Started { get; private set; }
            public bool Stopped { get; private set; }
            public bool Disposed { get; private set; }
            public List<byte> WrittenBytes { get; } = new();

            public FakeShellBackend(bool isPty, bool throwPtyUnavailable = false)
            {
                IsPty = isPty;
                _throwPtyUnavailable = throwPtyUnavailable;
            }

            public void Start(Action<ReadOnlySpan<byte>> onOutput, Action<int> onExited)
            {
                if (_throwPtyUnavailable)
                {
                    throw new PtyUnavailableException("simulated unavailable");
                }

                Started = true;
            }

            public void Write(ReadOnlySpan<byte> data) => WrittenBytes.AddRange(data.ToArray());

            public void Resize(short cols, short rows)
            {
            }

            public int Stop()
            {
                Stopped = true;
                return 0;
            }

            public void Dispose() => Disposed = true;
        }

        /// <summary>
        /// Fires onExited shortly after Start and makes Stop() block until the exit
        /// was actually emitted (the runner's onExit callback). The exit callback needs
        /// the runner's lifecycle lock, so Stop() must not hold that lock while the
        /// backend waits — otherwise the callback stalls until Stop's timeout.
        /// </summary>
        private sealed class GateBackend : IShellSessionBackend
        {
            private readonly ManualResetEventSlim _exitEmitted;

            public GateBackend(ManualResetEventSlim exitEmitted)
            {
                _exitEmitted = exitEmitted;
            }

            public int ProcessId => 4243;
            public bool IsPty => true;

            public void Start(Action<ReadOnlySpan<byte>> onOutput, Action<int> onExited)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200).ConfigureAwait(false);
                    onExited(0);
                });
            }

            public void Write(ReadOnlySpan<byte> data)
            {
            }

            public void Resize(short cols, short rows)
            {
            }

            public int Stop() => _exitEmitted.Wait(3000) ? 0 : -1;

            public void Dispose()
            {
            }
        }

        [TestMethod]
        public void ShellSessionRunner_Stop_DoesNotHoldLifecycleLockAcrossBackendStop()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            using var exitEmitted = new ManualResetEventSlim(false);
            var backend = new GateBackend(exitEmitted);
            var runner = new ShellSessionRunner(
                new ShellStartOptions("cmd.exe", 80, 24, 0),
                "stop-gate-1",
                mm,
                tokenManager: null,
                onExit: _ => exitEmitted.Set(),
                backendFactory: _ => backend);

            Assert.IsTrue(runner.Start());

            // Act — the backend's Stop() blocks until the exit callback (which needs
            // the lifecycle lock) has run; Stop must not hold that lock meanwhile.
            var stopwatch = Stopwatch.StartNew();
            runner.Stop();
            stopwatch.Stop();

            // Assert
            Assert.IsTrue(exitEmitted.IsSet, "Exit callback never completed: Stop() held the lifecycle lock while the backend waited on its exit callback.");
            Assert.IsTrue(
                stopwatch.ElapsedMilliseconds < 1500,
                $"Stop() stalled {stopwatch.ElapsedMilliseconds}ms behind its own exit callback.");
        }

        private static async Task<string> WaitForInteractiveTextAsync(
            MessageManager mm,
            string taskId,
            string expectedSubstring,
            TimeSpan timeout,
            string initial = "")
        {
            string accumulated = initial;
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline && !accumulated.Contains(expectedSubstring, StringComparison.Ordinal))
            {
                if (mm.HasResponses())
                {
                    GetTasking? gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                    if (gt?.interactive is not null)
                    {
                        foreach (InteractMessage msg in gt.interactive.Where(m => m.task_id == taskId))
                        {
                            accumulated += Misc.Base64Decode(msg.data);
                        }
                    }
                }
                else
                {
                    await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
                }
            }

            return accumulated;
        }

        private static async Task<(List<InteractMessage> Interactive, TaskResponse? Completed)> WaitForTaskExitAsync(
            MessageManager mm,
            string taskId,
            TimeSpan timeout)
        {
            var interactive = new List<InteractMessage>();
            TaskResponse? completed = null;
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline && (completed is null || !interactive.Any(m => m.message_type == InteractiveMessageType.Exit)))
            {
                if (mm.HasResponses())
                {
                    GetTasking? gt = JsonSerializer.Deserialize<GetTasking>(mm.GetAgentResponseString());
                    if (gt?.interactive is not null)
                    {
                        interactive.AddRange(gt.interactive.Where(m => m.task_id == taskId));
                    }

                    if (gt?.responses is not null)
                    {
                        foreach (string raw in gt.responses)
                        {
                            TaskResponse? candidate = JsonSerializer.Deserialize<TaskResponse>(raw);
                            if (candidate is not null && candidate.task_id == taskId && candidate.completed)
                            {
                                completed = candidate;
                            }
                        }
                    }
                }
                else
                {
                    await mm.WaitForResponsesAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
                }
            }

            return (interactive, completed);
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
