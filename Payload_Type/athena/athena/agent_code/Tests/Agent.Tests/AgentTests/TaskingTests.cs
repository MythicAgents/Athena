using System.Text.Json;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class TaskingTests
    {
        [TestMethod]
        public async Task OnTaskingReceived_MultipleTasks_DispatchesAllInOrder()
        {
            // Arrange
            var dsParams = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["action"] = "connect",
                ["username"] = "testuser",
            });
            var taskManager = new TestTaskManager();
            var profile = new TestProfile(new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask>
                {
                    new ServerTask { id = "t1", command = "whoami", parameters = string.Empty },
                    new ServerTask { id = "t2", command = "env", parameters = string.Empty },
                    new ServerTask { id = "t3", command = "ds", parameters = dsParams },
                },
                socks = new List<ServerDatagram>(),
                rpfwd = new List<ServerDatagram>(),
                delegates = new List<DelegateMessage>(),
            });
            var agent = new AthenaCore(
                new IProfile[] { profile },
                taskManager,
                new TestLogger(),
                new TestAgentConfig { sleep = 0, jitter = 0 },
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            await agent.Start();

            // Assert
            ServerJob[] dispatched = taskManager.jobs.ToArray();
            Assert.AreEqual(3, dispatched.Length);
            CollectionAssert.AreEqual(new[] { "t1", "t2", "t3" }, dispatched.Select(j => j.task.id).ToArray());
            CollectionAssert.AreEqual(new[] { "whoami", "env", "ds" }, dispatched.Select(j => j.task.command).ToArray());
            Assert.AreEqual(dsParams, dispatched[2].task.parameters);
        }

        [TestMethod]
        public void OnTaskingReceived_RoutesAllResponseChannels()
        {
            // Arrange
            var taskManager = new TestTaskManager();
            var profile = new TestProfile();
            _ = new AthenaCore(
                new IProfile[] { profile },
                taskManager,
                new TestLogger(),
                new TestAgentConfig(),
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            var response = new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask> { new ServerTask { id = "t-1", command = "pwd", parameters = string.Empty } },
                socks = new List<ServerDatagram> { new ServerDatagram(1, "AQID", false) },
                rpfwd = new List<ServerDatagram> { new ServerDatagram(2, "BAUG", false) },
                delegates = new List<DelegateMessage> { new DelegateMessage { c2_profile = "smb", uuid = "child-1", message = "abc" } },
                responses = new List<ServerTaskingResponse> { new ServerTaskingResponse { task_id = "dl-1", status = "success" } },
                interactive = new List<InteractMessage> { new InteractMessage { task_id = "sh-1", data = "aGk=" } },
            };

            // Act
            profile.RaiseTasking(new TaskingReceivedArgs(response));

            // Assert
            Assert.AreEqual(1, taskManager.jobs.Count);
            Assert.AreEqual(2, taskManager.ProxyResponses.Count);
            CollectionAssert.AreEquivalent(
                new[] { "socks", "rportfwd" },
                taskManager.ProxyResponses.Select(p => p.Type).ToArray());
            Assert.AreEqual(1, taskManager.DelegateResponses.Count);
            Assert.AreEqual(1, taskManager.ServerResponses.Count);
            Assert.AreEqual(1, taskManager.InteractiveResponses.Count);
        }
    }
}
