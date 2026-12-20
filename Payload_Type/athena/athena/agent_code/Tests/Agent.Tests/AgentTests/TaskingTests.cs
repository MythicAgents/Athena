using System.Text.Json;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class TaskingTests
    {
        [TestMethod]
        public async Task OnTaskingReceived_SingleTask_DispatchesJobToTaskManager()
        {
            // Arrange
            var taskManager = new TestTaskManager();
            var profile = new TestProfile(new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask>
                {
                    new ServerTask { id = "task-1", command = "whoami", parameters = string.Empty }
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
            Assert.AreEqual(1, taskManager.jobs.Count);
            Assert.IsTrue(taskManager.jobs.TryPeek(out ServerJob? job));
            Assert.AreEqual("task-1", job.task.id);
            Assert.AreEqual("whoami", job.task.command);
        }

        [TestMethod]
        public async Task OnTaskingReceived_MultipleTasks_DispatchesAllInOrder()
        {
            // Arrange
            var ldapParams = JsonSerializer.Serialize(new Dictionary<string, string>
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
                    new ServerTask { id = "t3", command = "ldap", parameters = ldapParams },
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
            CollectionAssert.AreEqual(new[] { "whoami", "env", "ldap" }, dispatched.Select(j => j.task.command).ToArray());
            Assert.AreEqual(ldapParams, dispatched[2].task.parameters);
        }

        [TestMethod]
        public async Task OnTaskingReceived_EmptyTasking_DispatchesNothing()
        {
            // Arrange
            var taskManager = new TestTaskManager();
            var profile = new TestProfile(new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask>(),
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
            Assert.AreEqual(0, taskManager.jobs.Count);
            Assert.AreEqual(0, taskManager.ProxyResponses.Count);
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

        [TestMethod]
        public void OnTaskingReceived_NullTaskingResponse_DoesNotThrowOrDispatch()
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

            // Act
            profile.RaiseTasking(new TaskingReceivedArgs(null!));

            // Assert
            Assert.AreEqual(0, taskManager.jobs.Count);
            Assert.AreEqual(0, taskManager.ProxyResponses.Count);
            Assert.AreEqual(0, taskManager.DelegateResponses.Count);
            Assert.AreEqual(0, taskManager.ServerResponses.Count);
            Assert.AreEqual(0, taskManager.InteractiveResponses.Count);
        }
    }
}
