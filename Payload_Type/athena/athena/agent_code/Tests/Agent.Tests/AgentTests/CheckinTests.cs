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
        public async Task CheckIn_ProfileThrows_ReturnsFalseAndPreservesUuid()
        {
            // Arrange
            const string initialUuid = "original-uuid-4444";
            var config = new TestAgentConfig { uuid = initialUuid };
            var profile = new TestProfile
            {
                CheckinHandler = _ => throw new InvalidOperationException("Transport unreachable")
            };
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
        public async Task CheckIn_NoProfilesConfigured_ReturnsFalse()
        {
            // Arrange
            var config = new TestAgentConfig();
            var agent = new AthenaCore(
                Array.Empty<IProfile>(),
                new TestTaskManager(),
                new TestLogger(),
                config,
                new TestTokenManager(),
                Array.Empty<IAgentMod>());

            // Act
            bool checkedIn = await agent.CheckIn();

            // Assert
            Assert.IsFalse(checkedIn);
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
        public async Task Start_NoProfilesConfigured_ReturnsWithoutRunningMods()
        {
            // Arrange
            var mod = new RecordingAgentMod();
            var agent = new AthenaCore(
                Array.Empty<IProfile>(),
                new TestTaskManager(),
                new TestLogger(),
                new TestAgentConfig(),
                new TestTokenManager(),
                new IAgentMod[] { mod });

            // Act
            await agent.Start();

            // Assert
            Assert.AreEqual(0, mod.CallCount);
        }
    }
}
