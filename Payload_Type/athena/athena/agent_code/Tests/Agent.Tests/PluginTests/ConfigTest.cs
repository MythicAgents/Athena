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

        private static List<string> ReadStringArray(JsonElement parent, string propertyName)
        {
            var list = new List<string>();
            foreach (JsonElement item in parent.GetProperty(propertyName).EnumerateArray())
            {
                list.Add(item.GetString() ?? string.Empty);
            }

            return list;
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

            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            JsonElement root = doc.RootElement;
            Assert.AreEqual(1000, root.GetProperty("sleep").GetInt32());
            Assert.AreEqual(35, root.GetProperty("jitter").GetInt32());
            List<string> updated = ReadStringArray(root, "updated");
            CollectionAssert.Contains(updated, "sleep");
            CollectionAssert.Contains(updated, "jitter");
            Assert.AreEqual(0, ReadStringArray(root, "warnings").Count);
        }

        [TestMethod]
        public async Task Execute_NegativeSleepAndJitter_PreservesExistingValues()
        {
            // Arrange
            var (plugin, config, mm) = CreateHarness();
            int initialSleep = config.sleep;
            int initialJitter = config.jitter;
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["sleep"] = -1000,
                ["jitter"] = -1000,
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.AreEqual(initialSleep, config.sleep);
            Assert.AreEqual(initialJitter, config.jitter);
            Assert.IsNotNull(response);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual(initialSleep, doc.RootElement.GetProperty("sleep").GetInt32());
            Assert.AreEqual(initialJitter, doc.RootElement.GetProperty("jitter").GetInt32());
            Assert.AreEqual(0, ReadStringArray(doc.RootElement, "updated").Count);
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
            TaskResponse? validResponse = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(validResponse);
            using (JsonDocument validDoc = JsonDocument.Parse(validResponse.user_output))
            {
                Assert.AreEqual(65536, validDoc.RootElement.GetProperty("chunk_size").GetInt32());
                CollectionAssert.Contains(ReadStringArray(validDoc.RootElement, "updated"), "chunk_size");
            }

            await plugin.Execute(zeroJob);
            TaskResponse? zeroResponse = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.AreEqual(65536, config.chunk_size);
            Assert.IsNotNull(zeroResponse);
            using JsonDocument zeroDoc = JsonDocument.Parse(zeroResponse.user_output);
            Assert.AreEqual(65536, zeroDoc.RootElement.GetProperty("chunk_size").GetInt32());
            Assert.AreEqual(0, ReadStringArray(zeroDoc.RootElement, "updated").Count);
            List<string> warnings = ReadStringArray(zeroDoc.RootElement, "warnings");
            Assert.IsTrue(warnings.Any(w => w.Contains("chunk_size must be greater than 0", StringComparison.Ordinal)));
        }

        [TestMethod]
        public async Task Execute_BooleanAndInjectFlags_UpdatesConfigProperties()
        {
            // Arrange
            var (plugin, config, mm) = CreateHarness();
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["inject"] = 3,
                ["prettyOutput"] = "true",
                ["debug"] = "true",
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.AreEqual(3, config.inject);
            Assert.IsTrue(config.prettyOutput);
            Assert.IsTrue(config.debug);
            Assert.IsNotNull(response);

            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            JsonElement root = doc.RootElement;
            Assert.AreEqual(3, root.GetProperty("inject").GetInt32());
            Assert.IsTrue(root.GetProperty("pretty_output").GetBoolean());
            Assert.IsTrue(root.GetProperty("debug").GetBoolean());
            List<string> updated = ReadStringArray(root, "updated");
            CollectionAssert.Contains(updated, "inject");
            CollectionAssert.Contains(updated, "pretty_output");
            CollectionAssert.Contains(updated, "debug");
        }

        [TestMethod]
        public async Task Execute_ValidKillDate_UpdatesKillDate()
        {
            // Arrange
            var (plugin, config, mm) = CreateHarness();
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["sleep"] = -1,
                ["jitter"] = -1,
                ["killdate"] = "2028-10-15",
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.AreEqual(new DateTime(2028, 10, 15), config.killDate);
            Assert.IsNotNull(response);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            string? killDateStr = doc.RootElement.GetProperty("kill_date").GetString();
            Assert.IsNotNull(killDateStr);
            StringAssert.StartsWith(killDateStr, "2028-10-15");
            CollectionAssert.Contains(ReadStringArray(doc.RootElement, "updated"), "kill_date");
            Assert.AreEqual(0, ReadStringArray(doc.RootElement, "warnings").Count);
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("not-a-date")]
        [DataRow("01/01/0001")]
        public async Task Execute_InvalidOrMinKillDate_PreservesExistingKillDate(string badKillDate)
        {
            // Arrange
            var (plugin, config, mm) = CreateHarness();
            DateTime initialKillDate = config.killDate;
            using var job = MakeConfigJob(new Dictionary<string, object>
            {
                ["sleep"] = -1,
                ["jitter"] = -1,
                ["killdate"] = badKillDate,
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.AreEqual(initialKillDate, config.killDate);
            Assert.IsNotNull(response);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            CollectionAssert.DoesNotContain(ReadStringArray(doc.RootElement, "updated"), "kill_date");
            if (badKillDate == "not-a-date")
            {
                List<string> warnings = ReadStringArray(doc.RootElement, "warnings");
                Assert.IsTrue(warnings.Any(w => w.Contains("Invalid date format", StringComparison.Ordinal)));
            }
        }

        [TestMethod]
        public async Task Execute_MalformedJson_ReturnsStructuredErrorResponse()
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
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.IsFalse(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
            Assert.AreEqual("config_error", doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task Execute_NullParameters_ReturnsInvalidParametersError()
        {
            // Arrange
            var (plugin, _, mm) = CreateHarness();
            using var job = new ServerJob(new ServerTask
            {
                id = "1",
                command = "config",
                parameters = "null",
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual("Invalid parameters", doc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("invalid_parameters", doc.RootElement.GetProperty("code").GetString());
        }
    }
}
