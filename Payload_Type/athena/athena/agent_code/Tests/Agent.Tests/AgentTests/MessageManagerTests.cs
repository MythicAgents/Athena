using System.Text.Json;
using Agent.Managers;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class MessageManagerTests
    {
        [TestMethod]
        public void WriteAndWriteLine_SameTaskId_CoalescesOutputStatusAndCompletion()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());

            // Act
            mm.Write("hello ", "t-1", completed: false);
            mm.WriteLine("world", "t-1", completed: false);
            mm.Write("done", "t-1", completed: true, status: "success");

            // Assert
            Assert.IsTrue(mm.HasResponses());
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);

            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("t-1", parsed.task_id);
            Assert.AreEqual($"hello world{Environment.NewLine}done", parsed.user_output);
            Assert.IsTrue(parsed.completed);
            Assert.AreEqual("success", parsed.status);
            Assert.IsFalse(mm.HasResponses());
        }

        [TestMethod]
        public void AddTaskResponse_CoalescesProcessResponsesAndFileIdForSameTask()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());

            // Act
            mm.AddTaskResponse(new TaskResponse
            {
                task_id = "t-merge",
                user_output = "part1",
                completed = false,
                process_response = new Dictionary<string, string> { ["k1"] = "v1" },
            });
            mm.AddTaskResponse(new TaskResponse
            {
                task_id = "t-merge",
                user_output = "part2",
                completed = true,
                status = "completed",
                file_id = "file-99",
                process_response = new Dictionary<string, string> { ["k1"] = "v2", ["k2"] = "only2" },
            });

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual($"part1{Environment.NewLine}part2", parsed.user_output);
            Assert.IsTrue(parsed.completed);
            Assert.AreEqual("completed", parsed.status);
            Assert.AreEqual("file-99", parsed.file_id);
            Assert.IsNotNull(parsed.process_response);
            Assert.AreEqual($"v1{Environment.NewLine}v2", parsed.process_response["k1"]);
            Assert.AreEqual("only2", parsed.process_response["k2"]);
        }

        [TestMethod]
        public void AddTaskResponse_CompletedResponse_RemovesActiveJobOnDrain()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var job = new ServerJob(new ServerTask { id = "job-42", command = "cat" });
            mm.AddJob(job);
            Assert.IsTrue(mm.TryGetJob("job-42", out ServerJob? fetched));
            Assert.AreSame(job, fetched);

            // Act
            mm.Write("output", "job-42", completed: true);
            _ = mm.GetTaskResponses();

            // Assert
            Assert.IsFalse(mm.TryGetJob("job-42", out _));
            Assert.AreEqual(0, mm.GetJobs().Count);
        }

        [TestMethod]
        public void AddKeystroke_AggregatesByWindowTitleAndDrainsIntoKeyPressTaskResponse()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());

            // Act
            mm.AddKeystroke("Notepad", "kl-1", "a");
            mm.AddKeystroke("Notepad", "kl-1", "bc");
            mm.AddKeystroke("Terminal", "kl-1", "ls");

            // Assert
            Assert.IsTrue(mm.HasResponses());
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);

            KeyPressTaskResponse? parsed = JsonSerializer.Deserialize<KeyPressTaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("kl-1", parsed.task_id);
            Assert.AreEqual(2, parsed.keylogs.Count);
            Assert.AreEqual("abc", parsed.keylogs.Single(k => k.window_title == "Notepad").keystrokes);
            Assert.AreEqual("ls", parsed.keylogs.Single(k => k.window_title == "Terminal").keystrokes);
            Assert.IsFalse(mm.HasResponses());
        }

        [TestMethod]
        public void GetAgentResponseString_IncludesDelegatesInteractiveAndTaskResponses_AndClearsQueues()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            mm.AddDelegateMessage(new DelegateMessage { c2_profile = "smb", uuid = "u1", message = "m1" });
            mm.AddInteractMessage(new InteractMessage { task_id = "sh-1", data = "ZGF0YQ==" });
            mm.AddTaskResponse("{\"task_id\":\"raw-1\",\"user_output\":\"raw\"}");

            // Act
            string json = mm.GetAgentResponseString();

            // Assert
            GetTasking? parsed = JsonSerializer.Deserialize<GetTasking>(json);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("get_tasking", parsed.action);
            Assert.AreEqual(-1, parsed.tasking_size);
            Assert.IsNotNull(parsed.delegates);
            Assert.AreEqual(1, parsed.delegates.Count);
            Assert.AreEqual("u1", parsed.delegates[0].uuid);
            Assert.IsNotNull(parsed.interactive);
            Assert.AreEqual(1, parsed.interactive.Count);
            Assert.AreEqual("sh-1", parsed.interactive[0].task_id);
            Assert.AreEqual(1, parsed.responses.Count);
            Assert.IsFalse(mm.HasResponses());
        }

        [TestMethod]
        public void CaptureAndReleaseStdOut_TracksBusyStateAndPreventsDoubleCapture()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            TextWriter originalOut = Console.Out;

            try
            {
                // Act & Assert
                Assert.IsFalse(mm.StdIsBusy());
                Assert.IsTrue(mm.CaptureStdOut("task-1"));
                Assert.IsTrue(mm.StdIsBusy());
                Assert.IsFalse(mm.CaptureStdOut("task-2"));

                Assert.IsTrue(mm.ReleaseStdOut());
                Assert.IsFalse(mm.StdIsBusy());
                Assert.AreSame(originalOut, Console.Out);
            }
            finally
            {
                mm.ReleaseStdOut();
            }
        }

        [TestMethod]
        public void WriteJson_DoesNotCoalesceWithOtherResponsesForSameTask()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            var job = new ServerJob(new ServerTask { id = "json-1", command = "whoami" });
            mm.AddJob(job);

            // Act
            mm.WriteJson("json-1", new LoadResultOutput { Command = "a", Loaded = true }, StructuredOutputJsonContext.Default.LoadResultOutput, completed: false);
            mm.WriteJson("json-1", new LoadResultOutput { Command = "b", Loaded = true }, StructuredOutputJsonContext.Default.LoadResultOutput, completed: true);

            // Assert
            Assert.IsFalse(mm.TryGetJob("json-1", out _));
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(2, responses.Count);

            TaskResponse? r1 = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(responses[1]);
            Assert.IsNotNull(r1);
            Assert.IsNotNull(r2);
            Assert.IsFalse(r1.completed);
            Assert.IsTrue(r2.completed);

            using JsonDocument d1 = JsonDocument.Parse(r1.user_output);
            using JsonDocument d2 = JsonDocument.Parse(r2.user_output);
            Assert.AreEqual("a", d1.RootElement.GetProperty("command").GetString());
            Assert.AreEqual("b", d2.RootElement.GetProperty("command").GetString());
        }

        [TestMethod]
        public void WriteNdJsonAndWriteComplete_ProducesValidNewlineDelimitedJsonWithoutTrailingProse()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());

            // Act
            mm.WriteNdJson("nd-1", new StreamOutputChunk { Stream = "stdout", Text = "line1" }, StructuredOutputJsonContext.Default.StreamOutputChunk);
            mm.WriteNdJson("nd-1", new StreamOutputChunk { Stream = "stderr", Text = "line2" }, StructuredOutputJsonContext.Default.StreamOutputChunk);
            mm.WriteComplete("nd-1");

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.IsTrue(parsed.completed);

            string[] lines = parsed.user_output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(2, lines.Length);
            using JsonDocument d1 = JsonDocument.Parse(lines[0]);
            using JsonDocument d2 = JsonDocument.Parse(lines[1]);
            Assert.AreEqual("stdout", d1.RootElement.GetProperty("stream").GetString());
            Assert.AreEqual("line1", d1.RootElement.GetProperty("text").GetString());
            Assert.AreEqual("stderr", d2.RootElement.GetProperty("stream").GetString());
            Assert.AreEqual("line2", d2.RootElement.GetProperty("text").GetString());
        }

        [TestMethod]
        public void AddKeystroke_NewSessionUsesNewTaskIdAndIgnoresInvalidInputs()
        {
            // Arrange
            using var mm = new MessageManager();

            // Act: first session
            mm.AddKeystroke("Editor", "kl-1", "abc");
            List<string> firstDrain = mm.GetTaskResponses();

            // Invalid inputs should be ignored without leaking state
            mm.AddKeystroke("Editor", "", "ignored");
            mm.AddKeystroke("Editor", "kl-2", "");
            Assert.IsFalse(mm.HasResponses());

            // Second session with null window title
            mm.AddKeystroke(null!, "kl-2", "xyz");
            List<string> secondDrain = mm.GetTaskResponses();

            // Assert
            Assert.AreEqual(1, firstDrain.Count);
            KeyPressTaskResponse? r1 = JsonSerializer.Deserialize<KeyPressTaskResponse>(firstDrain[0]);
            Assert.IsNotNull(r1);
            Assert.AreEqual("kl-1", r1.task_id);
            Assert.AreEqual("abc", r1.keylogs.Single().keystrokes);

            Assert.AreEqual(1, secondDrain.Count);
            KeyPressTaskResponse? r2 = JsonSerializer.Deserialize<KeyPressTaskResponse>(secondDrain[0]);
            Assert.IsNotNull(r2);
            Assert.AreEqual("kl-2", r2.task_id);
            Assert.AreEqual(string.Empty, r2.keylogs.Single().window_title);
            Assert.AreEqual("xyz", r2.keylogs.Single().keystrokes);
        }

        [TestMethod]
        public void AddTaskResponse_CoalescingDoesNotMutateCallerInstance()
        {
            // Arrange
            using var mm = new MessageManager();
            var originalProcessResponse = new Dictionary<string, string> { ["k1"] = "v1" };
            var first = new TaskResponse
            {
                task_id = "t-alias",
                user_output = "part1",
                completed = false,
                status = "running",
                process_response = originalProcessResponse,
            };

            // Act
            mm.AddTaskResponse(first);
            mm.AddTaskResponse(new TaskResponse
            {
                task_id = "t-alias",
                user_output = "part2",
                completed = true,
                status = "completed",
                process_response = new Dictionary<string, string> { ["k1"] = "v2", ["k2"] = "only2" },
            });

            // Assert caller object was not mutated
            Assert.AreEqual("part1", first.user_output);
            Assert.IsFalse(first.completed);
            Assert.AreEqual("running", first.status);
            Assert.AreEqual(1, originalProcessResponse.Count);
            Assert.AreEqual("v1", originalProcessResponse["k1"]);

            // Assert merged output is still intact
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(mm.GetTaskResponses().Single());
            Assert.IsNotNull(parsed);
            Assert.AreEqual($"part1{Environment.NewLine}part2", parsed.user_output);
            Assert.IsTrue(parsed.completed);
            Assert.AreEqual($"v1{Environment.NewLine}v2", parsed.process_response["k1"]);
            Assert.AreEqual("only2", parsed.process_response["k2"]);
        }

        [TestMethod]
        public void WriteRawJson_PreservesFifoOrderAndIgnoresNullOrEmptyTaskId()
        {
            // Arrange
            using var mm = new MessageManager();

            // Act
            mm.Write("first", "fifo-1", completed: false);
            mm.WriteRawJson("fifo-1", "{\"step\":2}", completed: false);
            mm.Write("third", "fifo-1", completed: true);

            mm.Write("ignored", "", completed: true);
            mm.WriteLine("ignored", null!, completed: true);
            mm.WriteRawJson("", "{\"ignored\":true}");
            mm.WriteError(null!, "ignored");
            mm.WriteComplete("");
            mm.AddJob(new ServerJob(new ServerTask { id = "" }));

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(3, responses.Count);
            Assert.AreEqual("first", JsonSerializer.Deserialize<TaskResponse>(responses[0])?.user_output);
            Assert.AreEqual("{\"step\":2}", JsonSerializer.Deserialize<TaskResponse>(responses[1])?.user_output);
            Assert.AreEqual("third", JsonSerializer.Deserialize<TaskResponse>(responses[2])?.user_output);
            Assert.AreEqual(0, mm.GetJobs().Count);
        }

        [TestMethod]
        public void CaptureStdOut_ConcurrentCallersAllowSingleWinner()
        {
            // Arrange
            using var mm = new MessageManager();
            TextWriter originalOut = Console.Out;
            const int threadCount = 8;
            using var startGate = new ManualResetEventSlim(false);
            int winners = 0;

            try
            {
                // Act
                Task[] tasks = Enumerable.Range(0, threadCount)
                    .Select(i => Task.Run(() =>
                    {
                        startGate.Wait();
                        if (mm.CaptureStdOut($"task-{i}"))
                        {
                            Interlocked.Increment(ref winners);
                        }
                    }))
                    .ToArray();

                startGate.Set();
                Task.WaitAll(tasks);

                // Assert
                Assert.AreEqual(1, winners);
                Assert.IsTrue(mm.StdIsBusy());

                mm.ReleaseStdOut();
                Assert.IsFalse(mm.StdIsBusy());
                Assert.AreSame(originalOut, Console.Out);
            }
            finally
            {
                mm.ReleaseStdOut();
            }
        }
    }
}
