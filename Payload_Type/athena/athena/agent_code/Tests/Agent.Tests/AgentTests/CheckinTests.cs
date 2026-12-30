using System.Diagnostics;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class CheckinTests
    {
        private sealed class RecordingAgentMod : IAgentMod
        {
            private readonly bool _throwOnGo;
            public int CallCount { get; private set; }

            public RecordingAgentMod(bool throwOnGo = false)
            {
                _throwOnGo = throwOnGo;
            }

            public Task Go()
            {
                CallCount++;
                if (_throwOnGo)
                {
                    throw new InvalidOperationException("Simulated mod failure.");
                }

                return Task.CompletedTask;
            }
        }

        [TestMethod]
        public async Task CheckIn_SuccessResponse_UpdatesUuidAndPopulatesCheckinPayload()
        {
            // Arrange
            const string initialUuid = "initial-uuid-1111";
            const string assignedUuid = "assigned-uuid-2222";

            var config = new TestAgentConfig { uuid = initialUuid };
            var profile = new TestProfile(new CheckinResponse
            {
                status = "success",
                action = "checkin",
                id = assignedUuid,
                encryption_key = string.Empty,
                decryption_key = string.Empty,
                process_name = string.Empty,
            });
            var agent = new AthenaCore(
                new IProfile[] { profile },
                new TestTaskManager(),
                new TestLogger(),
                config,
                new TestTokenManager(),
                new IAgentMod[] { new TestAgentMod() });

            // Act
            bool checkedIn = await agent.CheckIn();

            // Assert
            Assert.IsTrue(checkedIn);
            Assert.AreEqual(assignedUuid, config.uuid);
            Assert.AreEqual(1, profile.ReceivedCheckins.Count);

            Checkin sent = profile.ReceivedCheckins[0];
            Assert.AreEqual("checkin", sent.action);
            Assert.AreEqual(initialUuid, sent.uuid);
            Assert.AreEqual(Environment.UserName, sent.user);
            Assert.AreEqual(Process.GetCurrentProcess().Id, sent.pid);
            Assert.AreEqual(1, sent.integrity_level);
        }

        [TestMethod]
        public async Task CheckIn_FailedResponse_ReturnsFalseAndPreservesUuid()
        {
            // Arrange
            const string initialUuid = "original-uuid-3333";
            var config = new TestAgentConfig { uuid = initialUuid };
            var profile = new TestProfile(new CheckinResponse
            {
                status = "failed",
                action = "checkin",
                id = "should-not-be-applied",
                encryption_key = string.Empty,
                decryption_key = string.Empty,
                process_name = string.Empty,
            });
            var agent = new AthenaCore(
                new IProfile[] { profile },
                new TestTaskManager(),
                new TestLogger(),
                config,
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            bool checkedIn = await agent.CheckIn();

            // Assert
            Assert.IsFalse(checkedIn);
            Assert.AreEqual(initialUuid, config.uuid);
        }

        [TestMethod]
        public async Task Start_AppliesAllModsEvenWhenOneThrows_AndStartsBeaconAfterRetrySuccess()
        {
            // Arrange
            const string assignedUuid = "retry-assigned-uuid";
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            int attempts = 0;
            var profile = new TestProfile
            {
                CheckinHandler = _ =>
                {
                    attempts++;
                    if (attempts < 2)
                    {
                        return Task.FromResult(new CheckinResponse { status = "failed" });
                    }

                    return Task.FromResult(new CheckinResponse
                    {
                        status = "success",
                        action = "checkin",
                        id = assignedUuid
                    });
                }
            };
            var failingMod = new RecordingAgentMod(throwOnGo: true);
            var healthyMod = new RecordingAgentMod(throwOnGo: false);
            var agent = new AthenaCore(
                new IProfile[] { profile },
                new TestTaskManager(),
                new TestLogger(),
                config,
                new TestTokenManager(),
                new IAgentMod[] { failingMod, healthyMod });

            // Act
            await agent.Start();

            // Assert
            Assert.AreEqual(1, failingMod.CallCount);
            Assert.AreEqual(1, healthyMod.CallCount);
            Assert.AreEqual(2, profile.CheckinAttempts);
            Assert.AreEqual(assignedUuid, config.uuid);
            Assert.IsTrue(profile.StartBeaconCalled);
        }

        [TestMethod]
        public async Task Start_AllCheckinRetriesFail_DoesNotStartBeacon()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var profile = new TestProfile(new CheckinResponse { status = "failed" });
            var agent = new AthenaCore(
                new IProfile[] { profile },
                new TestTaskManager(),
                new TestLogger(),
                config,
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            await agent.Start();

            // Assert
            Assert.AreEqual(3, profile.CheckinAttempts);
            Assert.IsFalse(profile.StartBeaconCalled);
        }

        [TestMethod]
        public async Task Start_PrimaryCheckinFails_FailsOverToSecondaryProfileAndDispatchesTasking()
        {
            // Arrange
            const string secondaryUuid = "secondary-assigned-uuid";
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var taskManager = new TestTaskManager();
            var primary = new TestProfile(new CheckinResponse { status = "failed" });
            var secondary = new TestProfile(new CheckinResponse
            {
                status = "success",
                action = "checkin",
                id = secondaryUuid,
            })
            {
                getTaskingResponse = new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask> { new ServerTask { id = "sec-task-1", command = "whoami", parameters = string.Empty } },
                },
            };
            var agent = new AthenaCore(
                new IProfile[] { primary, secondary },
                taskManager,
                new TestLogger(),
                config,
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            await agent.Start();

            // Assert
            Assert.AreEqual(3, primary.CheckinAttempts);
            Assert.IsFalse(primary.StartBeaconCalled);
            Assert.AreEqual(1, secondary.CheckinAttempts);
            Assert.IsTrue(secondary.StartBeaconCalled);
            Assert.AreEqual(secondaryUuid, config.uuid);
            Assert.AreEqual(1, taskManager.jobs.Count);
            Assert.AreEqual("sec-task-1", taskManager.jobs.Single().task.id);
        }

        [TestMethod]
        public async Task Start_AllProfilesFailCheckin_TriesEachProfileThreeTimesAndStops()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var primary = new TestProfile(new CheckinResponse { status = "failed" });
            var secondary = new TestProfile(new CheckinResponse { status = "failed" });
            var agent = new AthenaCore(
                new IProfile[] { primary, secondary },
                new TestTaskManager(),
                new TestLogger(),
                config,
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            await agent.Start();

            // Assert
            Assert.AreEqual(3, primary.CheckinAttempts);
            Assert.AreEqual(3, secondary.CheckinAttempts);
            Assert.IsFalse(primary.StartBeaconCalled);
            Assert.IsFalse(secondary.StartBeaconCalled);
        }

        [TestMethod]
        public async Task Start_RuntimeBeaconFailoverAndWrapAround_UnsubscribesStaleProfile()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var taskManager = new TestTaskManager();
            var primary = new TestProfile(new CheckinResponse { status = "success", id = "p1-uuid" });
            var secondary = new TestProfile(new CheckinResponse { status = "success", id = "p2-uuid" });

            int primaryRun = 0;
            primary.StartBeaconHandler = () =>
            {
                primaryRun++;
                if (primaryRun == 1)
                {
                    primary.RaiseTasking(new TaskingReceivedArgs(new GetTaskingResponse
                    {
                        action = "get_tasking",
                        tasks = new List<ServerTask> { new ServerTask { id = "p1-t1", command = "whoami", parameters = string.Empty } },
                    }));
                    primary.HasBeaconFailed = true;
                    return Task.CompletedTask;
                }

                primary.HasBeaconFailed = false;
                primary.RaiseTasking(new TaskingReceivedArgs(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask> { new ServerTask { id = "p1-t2", command = "pwd", parameters = string.Empty } },
                }));
                return Task.CompletedTask;
            };

            secondary.StartBeaconHandler = () =>
            {
                // Stale event from inactive primary must be ignored
                primary.RaiseTasking(new TaskingReceivedArgs(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask> { new ServerTask { id = "stale-task", command = "env", parameters = string.Empty } },
                }));
                secondary.RaiseTasking(new TaskingReceivedArgs(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask> { new ServerTask { id = "p2-t1", command = "hostname", parameters = string.Empty } },
                }));
                throw new InvalidOperationException("simulated secondary beacon crash");
            };

            var agent = new AthenaCore(
                new IProfile[] { primary, secondary },
                taskManager,
                new TestLogger(),
                config,
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            await agent.Start();

            // Assert
            Assert.AreEqual(2, primary.StartBeaconAttempts);
            Assert.AreEqual(1, secondary.StartBeaconAttempts);
            Assert.AreEqual(1, primary.CheckinAttempts);
            Assert.AreEqual(0, secondary.CheckinAttempts);
            CollectionAssert.AreEqual(
                new[] { "p1-t1", "p2-t1", "p1-t2" },
                taskManager.jobs.Select(j => j.task.id).ToArray());
        }

        [TestMethod]
        public async Task Start_ImmediateBeaconFailuresOnAllProfiles_TerminatesWithoutLoopingForever()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var primary = new TestProfile(new CheckinResponse { status = "success", id = "p1" })
            {
                HasBeaconFailed = true,
            };
            var secondary = new TestProfile(new CheckinResponse { status = "success", id = "p2" })
            {
                HasBeaconFailed = true,
            };
            primary.StartBeaconHandler = () => Task.CompletedTask;
            secondary.StartBeaconHandler = () => Task.CompletedTask;

            var agent = new AthenaCore(
                new IProfile[] { primary, secondary },
                new TestTaskManager(),
                new TestLogger(),
                config,
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            await agent.Start();

            // Assert
            Assert.AreEqual(1, primary.StartBeaconAttempts);
            Assert.AreEqual(1, secondary.StartBeaconAttempts);
        }

        [TestMethod]
        public async Task Start_SwitchProfileAndListProfiles_SwitchesByNameAndIndexWithoutRecheckin()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var messageManager = new Agent.Managers.MessageManager(logger);
            var tokenManager = new TestTokenManager();
            var assemblyManager = new Agent.Managers.AssemblyManager(
                messageManager,
                logger,
                config,
                tokenManager,
                new TestSpawner(),
                new Agent.Managers.PythonManager());
            var taskManager = new Agent.Managers.TaskManager(logger, assemblyManager, messageManager, tokenManager);

            var primary = new TestProfile(new CheckinResponse { status = "success", id = "cb-uuid-1" }) { Name = "http" };
            var secondary = new TestProfile(new CheckinResponse { status = "success", id = "should-not-checkin" }) { Name = "websocket" };

            int primaryRun = 0;
            primary.StartBeaconHandler = () =>
            {
                primaryRun++;
                if (primaryRun == 1)
                {
                    primary.RaiseTasking(new TaskingReceivedArgs(new GetTaskingResponse
                    {
                        action = "get_tasking",
                        tasks = new List<ServerTask>
                        {
                            new ServerTask { id = "lp-1", command = "list-profiles", parameters = string.Empty },
                            new ServerTask { id = "sp-1", command = "switch-profile", parameters = "{\"profile\":\"websocket\"}" },
                        },
                    }));
                }

                return Task.CompletedTask;
            };

            secondary.StartBeaconHandler = () =>
            {
                secondary.RaiseTasking(new TaskingReceivedArgs(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = new List<ServerTask>
                    {
                        new ServerTask { id = "lp-2", command = "list-profiles", parameters = string.Empty },
                        new ServerTask { id = "sp-2", command = "switch-profile", parameters = "{\"profile\":\"0\"}" },
                    },
                }));
                return Task.CompletedTask;
            };

            var agent = new AthenaCore(
                new IProfile[] { primary, secondary },
                taskManager,
                logger,
                config,
                tokenManager,
                Array.Empty<IAgentMod>());

            // Act
            await agent.Start();

            // Assert
            Assert.IsTrue(primary.StopBeaconCalled);
            Assert.IsTrue(secondary.StopBeaconCalled);
            Assert.AreEqual(2, primary.StartBeaconAttempts);
            Assert.AreEqual(1, secondary.StartBeaconAttempts);
            Assert.AreEqual(1, primary.CheckinAttempts);
            Assert.AreEqual(0, secondary.CheckinAttempts);
            Assert.AreEqual("cb-uuid-1", config.uuid);

            List<TaskResponse> responses = messageManager.GetTaskResponses()
                .Select(json => System.Text.Json.JsonSerializer.Deserialize<TaskResponse>(json)!)
                .ToList();

            var lp1 = System.Text.Json.JsonSerializer.Deserialize<List<ProfileStatusOutput>>(responses.Single(r => r.task_id == "lp-1").user_output)!;
            Assert.AreEqual(2, lp1.Count);
            Assert.IsTrue(lp1[0].Active);
            Assert.IsFalse(lp1[1].Active);

            var sp1 = System.Text.Json.JsonSerializer.Deserialize<ProfileSwitchOutput>(responses.Single(r => r.task_id == "sp-1").user_output)!;
            Assert.IsTrue(sp1.Switched);
            Assert.AreEqual("http", sp1.PreviousProfile);
            Assert.AreEqual("websocket", sp1.ActiveProfile);
            Assert.AreEqual(1, sp1.ActiveIndex);

            var lp2 = System.Text.Json.JsonSerializer.Deserialize<List<ProfileStatusOutput>>(responses.Single(r => r.task_id == "lp-2").user_output)!;
            Assert.IsFalse(lp2[0].Active);
            Assert.IsTrue(lp2[1].Active);

            var sp2 = System.Text.Json.JsonSerializer.Deserialize<ProfileSwitchOutput>(responses.Single(r => r.task_id == "sp-2").user_output)!;
            Assert.IsTrue(sp2.Switched);
            Assert.AreEqual("websocket", sp2.PreviousProfile);
            Assert.AreEqual("http", sp2.ActiveProfile);
            Assert.AreEqual(0, sp2.ActiveIndex);
        }

        [TestMethod]
        public async Task SwitchProfile_AlreadyActiveOrUnknownProfile_HandlesNoOpAndErrorsWithoutStoppingBeacon()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var messageManager = new Agent.Managers.MessageManager(logger);
            var tokenManager = new TestTokenManager();
            var assemblyManager = new Agent.Managers.AssemblyManager(
                messageManager,
                logger,
                config,
                tokenManager,
                new TestSpawner(),
                new Agent.Managers.PythonManager());
            var taskManager = new Agent.Managers.TaskManager(logger, assemblyManager, messageManager, tokenManager);
            var primary = new TestProfile(new CheckinResponse { status = "success", id = "cb-uuid" }) { Name = "http" };
            var agent = new AthenaCore(
                new IProfile[] { primary },
                taskManager,
                logger,
                config,
                tokenManager,
                Array.Empty<IAgentMod>());

            // Act
            await taskManager.StartTaskAsync(new ServerJob(new ServerTask { id = "same", command = "switch-profile", parameters = "{\"profile\":\"http\"}" }));
            await taskManager.StartTaskAsync(new ServerJob(new ServerTask { id = "missing-name", command = "switch-profile", parameters = "{\"profile\":\"dns\"}" }));
            await taskManager.StartTaskAsync(new ServerJob(new ServerTask { id = "missing-idx", command = "switch-profile", parameters = "{\"profile\":\"9\"}" }));

            // Assert
            Assert.IsFalse(primary.StopBeaconCalled);
            List<TaskResponse> responses = messageManager.GetTaskResponses()
                .Select(json => System.Text.Json.JsonSerializer.Deserialize<TaskResponse>(json)!)
                .ToList();

            var sameOut = System.Text.Json.JsonSerializer.Deserialize<ProfileSwitchOutput>(responses.Single(r => r.task_id == "same").user_output)!;
            Assert.IsFalse(sameOut.Switched);
            Assert.AreEqual("http", sameOut.ActiveProfile);

            TaskResponse missingName = responses.Single(r => r.task_id == "missing-name");
            Assert.AreEqual("error", missingName.status);
            StringAssert.Contains(missingName.user_output, "profile_not_found");

            TaskResponse missingIdx = responses.Single(r => r.task_id == "missing-idx");
            Assert.AreEqual("error", missingIdx.status);
            StringAssert.Contains(missingIdx.user_output, "profile_not_found");
        }
    }
}
