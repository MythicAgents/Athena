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
    }
}
