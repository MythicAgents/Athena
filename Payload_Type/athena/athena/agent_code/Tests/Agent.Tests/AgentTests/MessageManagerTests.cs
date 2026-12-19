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
        public void WriteError_EmitsStructuredErrorJsonWithErrorStatus()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());

            // Act
            mm.WriteError("err-1", "Access denied", "access_denied");

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.AreEqual("error", parsed.status);
            Assert.IsTrue(parsed.completed);

            using JsonDocument doc = JsonDocument.Parse(parsed.user_output);
            Assert.AreEqual("Access denied", doc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("access_denied", doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public void CustomBrowserTaskResponse_SerializesExpectedMythicSchema()
        {
            // Arrange
            var response = new CustomBrowserTaskResponse
            {
                task_id = "cb-1",
                completed = true,
                user_output = "[]",
                custom_browser = new CustomBrowserData
                {
                    BrowserName = "registry",
                    Host = "HOST1",
                    Entries = new List<CustomBrowserEntry>
                    {
                        new CustomBrowserEntry
                        {
                            FullPath = @"HKLM\SOFTWARE",
                            DisplayPath = "SOFTWARE",
                            Name = "SOFTWARE",
                            IsFile = false,
                            HasChildren = true,
                        },
                    },
                },
            };

            // Act
            string json = response.ToJson();

            // Assert
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement cb = doc.RootElement.GetProperty("custom_browser");
            Assert.AreEqual("registry", cb.GetProperty("browser_name").GetString());
            Assert.AreEqual("HOST1", cb.GetProperty("host").GetString());
            Assert.AreEqual(1, cb.GetProperty("entries").GetArrayLength());
            Assert.AreEqual(@"HKLM\SOFTWARE", cb.GetProperty("entries")[0].GetProperty("full_path").GetString());
        }

        [TestMethod]
        public void CustomBrowserTaskResponse_NullCustomBrowser_OmitsPropertyFromJson()
        {
            // Arrange
            var response = new CustomBrowserTaskResponse
            {
                task_id = "cb-null",
                completed = true,
                user_output = "[]",
                custom_browser = null,
            };

            // Act
            string json = response.ToJson();

            // Assert
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.IsFalse(doc.RootElement.TryGetProperty("custom_browser", out _));
        }

        [TestMethod]
        public void WriteRawJson_FlushesPriorBufferedTaskResponseInFifoOrder()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());

            // Act
            mm.Write("first", "fifo-1", completed: false);
            mm.WriteRawJson("fifo-1", "{\"step\":2}", completed: false);
            mm.Write("third", "fifo-1", completed: true);

            // Assert
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(3, responses.Count);

            TaskResponse? r1 = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(responses[1]);
            TaskResponse? r3 = JsonSerializer.Deserialize<TaskResponse>(responses[2]);

            Assert.IsNotNull(r1);
            Assert.IsNotNull(r2);
            Assert.IsNotNull(r3);
            Assert.AreEqual("first", r1.user_output);
            Assert.IsFalse(r1.completed);
            Assert.AreEqual("{\"step\":2}", r2.user_output);
            Assert.IsFalse(r2.completed);
            Assert.AreEqual("third", r3.user_output);
            Assert.IsTrue(r3.completed);
        }

        [TestMethod]
        public void WriteComplete_RemovesActiveJobImmediately()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            mm.AddJob(new ServerJob(new ServerTask { id = "stream-1", command = "tail" }));
            Assert.IsTrue(mm.TryGetJob("stream-1", out _));

            // Act
            mm.WriteComplete("stream-1");

            // Assert (removed before GetTaskResponses is called)
            Assert.IsFalse(mm.TryGetJob("stream-1", out _));
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.IsTrue(parsed.completed);
            Assert.AreEqual(string.Empty, parsed.user_output);
        }

        [TestMethod]
        public void WriteNdJsonError_EmitsSingleLineErrorJsonAndRemovesActiveJob()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());
            mm.AddJob(new ServerJob(new ServerTask { id = "nd-err-1", command = "exec" }));

            // Act
            mm.WriteRawNdJson("nd-err-1", "   ");
            mm.WriteRawNdJson("nd-err-1", "{\"a\":1}\r\n{\"b\":2}");
            mm.WriteNdJsonError("nd-err-1", "Pipe closed", "process_output_error", completed: true);

            // Assert
            Assert.IsFalse(mm.TryGetJob("nd-err-1", out _));
            List<string> responses = mm.GetTaskResponses();
            Assert.AreEqual(1, responses.Count);
            TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(responses[0]);
            Assert.IsNotNull(parsed);
            Assert.IsTrue(parsed.completed);
            Assert.AreEqual("error", parsed.status);

            string[] lines = parsed.user_output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.AreEqual(2, lines.Length);
            Assert.AreEqual("{\"a\":1} {\"b\":2}", lines[0]);

            using JsonDocument errDoc = JsonDocument.Parse(lines[1]);
            Assert.AreEqual("Pipe closed", errDoc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("process_output_error", errDoc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public void NullOrEmptyTaskId_DoesNotThrowAcrossWriteAndJobMethods()
        {
            // Arrange
            var mm = new MessageManager(new TestLogger());

            // Act & Assert
            mm.Write("ignored", null!, completed: true);
            mm.Write("ignored", string.Empty, completed: false);
            mm.WriteLine("ignored", null!, completed: true);
            mm.WriteLine("ignored", string.Empty, completed: false);
            mm.WriteComplete(null!);
            mm.WriteRawNdJson(null!, "{\"ok\":true}", completed: true);
            mm.WriteNdJsonError(null!, "err", "code", completed: true);
            mm.CompleteJob(null!);
            Assert.IsFalse(mm.TryGetJob(null!, out _));
            Assert.IsFalse(mm.HasResponses());
        }
    }
}
