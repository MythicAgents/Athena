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
    }
}
