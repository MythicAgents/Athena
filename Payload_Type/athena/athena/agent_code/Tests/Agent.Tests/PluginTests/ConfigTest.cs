using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class ConfigTest
    {
        private static (IPlugin Plugin, TestAgentConfig Config, TestMessageManager MessageManager) CreateHarness()
        {
            var mm = new TestMessageManager();
            var config = new TestAgentConfig();
            IPlugin? loaded = new PluginLoader(mm, config).LoadPluginFromDisk("config");
            Assert.IsNotNull(loaded, "Failed to load config plugin.");
            return (loaded, config, mm);
        }

        private static ServerJob MakeConfigJob(object parameters)
        {
            return new ServerJob(new ServerTask
            {
                id = "1",
                command = "config",
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        [TestMethod]
        public async Task Execute_ValidSleepAndJitter_UpdatesConfigValues()
        {
            // Arrange
            var (plugin, config, mm) = CreateHarness();
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["sleep"] = 1000,
                ["jitter"] = 35,
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.AreEqual(1000, config.sleep);
            Assert.AreEqual(35, config.jitter);
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            StringAssert.Contains(response.user_output, "Updated sleep interval to 1000");
            StringAssert.Contains(response.user_output, "Updated jitter interval to 35");
        }

        [TestMethod]
        public async Task Execute_NegativeSleepAndJitter_PreservesExistingValues()
        {
            // Arrange
            var (plugin, config, _) = CreateHarness();
            int initialSleep = config.sleep;
            int initialJitter = config.jitter;
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["sleep"] = -1000,
                ["jitter"] = -1000,
            });

            // Act
            await plugin.Execute(job);

            // Assert
            Assert.AreEqual(initialSleep, config.sleep);
            Assert.AreEqual(initialJitter, config.jitter);
        }

        [TestMethod]
        public async Task Execute_ChunkSizeValidAndZero_UpdatesOrReportsValidationMessage()
        {
            // Arrange
            var (plugin, config, mm) = CreateHarness();
            using var validJob = MakeConfigJob(new Dictionary<string, object> { ["chunk_size"] = 65536 });
            using var zeroJob = MakeConfigJob(new Dictionary<string, object> { ["chunk_size"] = 0 });

            // Act
            await plugin.Execute(validJob);
            Assert.AreEqual(65536, config.chunk_size);

            await plugin.Execute(zeroJob);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.AreEqual(65536, config.chunk_size);
            Assert.IsNotNull(response);
            StringAssert.Contains(response.user_output, "chunk_size must be greater than 0");
        }

        [TestMethod]
        public async Task Execute_BooleanAndInjectFlags_UpdatesConfigProperties()
        {
            // Arrange
            var (plugin, config, _) = CreateHarness();
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["inject"] = 3,
                ["prettyOutput"] = "true",
                ["debug"] = "true",
            });

            // Act
            await plugin.Execute(job);

            // Assert
            Assert.AreEqual(3, config.inject);
            Assert.IsTrue(config.prettyOutput);
            Assert.IsTrue(config.debug);
        }

        [TestMethod]
        public async Task Execute_ValidKillDate_UpdatesKillDate()
        {
            // Arrange
            var (plugin, config, _) = CreateHarness();
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["sleep"] = -1,
                ["jitter"] = -1,
                ["killdate"] = "2028-10-15",
            });

            // Act
            await plugin.Execute(job);

            // Assert
            Assert.AreEqual(new DateTime(2028, 10, 15), config.killDate);
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("not-a-date")]
        [DataRow("01/01/0001")]
        public async Task Execute_InvalidOrMinKillDate_PreservesExistingKillDate(string badKillDate)
        {
            // Arrange
            var (plugin, config, _) = CreateHarness();
            DateTime initialKillDate = config.killDate;
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["sleep"] = -1,
                ["jitter"] = -1,
                ["killdate"] = badKillDate,
            });

            // Act
            await plugin.Execute(job);

            // Assert
            Assert.AreEqual(initialKillDate, config.killDate);
        }

        [TestMethod]
        public async Task Execute_MalformedJson_ReturnsErrorResponse()
        {
            // Arrange
            var (plugin, _, mm) = CreateHarness();
            using var job = new ServerJob(new ServerTask
            {
                id = "1",
                command = "config",
                parameters = "{invalid",
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
        }
    }
}
