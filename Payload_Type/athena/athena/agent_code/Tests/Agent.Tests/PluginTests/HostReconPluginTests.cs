using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class HostReconPluginTests
    {
        private static (IPlugin Plugin, TestMessageManager MessageManager, TestAgentConfig Config) LoadPlugin(string name, bool prettyOutput = true)
        {
            var mm = new TestMessageManager();
            var config = new TestAgentConfig { prettyOutput = prettyOutput };
            IPlugin? plugin = new PluginLoader(mm, config).LoadPluginFromDisk(name);
            Assert.IsNotNull(plugin, $"Failed to load {name} plugin.");
            return (plugin, mm, config);
        }

        private static ServerJob MakeJob(string command, string parameters = "{}", string taskId = "recon-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = parameters,
            });
        }

        [TestMethod]
        public async Task PwdPlugin_ReturnsStructuredCurrentWorkingDirectory()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("pwd");
            using var job = MakeJob("pwd");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual(Directory.GetCurrentDirectory(), doc.RootElement.GetProperty("path").GetString());
        }

        [TestMethod]
        public async Task HostnamePlugin_ReturnsStructuredMachineHostName()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("hostname");
            using var job = MakeJob("hostname");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual(Dns.GetHostName(), doc.RootElement.GetProperty("hostname").GetString());
        }

        [TestMethod]
        public async Task WhoamiPlugin_ReturnsStructuredDomainAndUserName()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("whoami");
            using var job = MakeJob("whoami");
            string expectedDomain = Environment.UserDomainName;
            string expectedUser = Environment.UserName;
            string expectedFullName = string.IsNullOrEmpty(expectedDomain)
                ? expectedUser
                : $"{expectedDomain}\\{expectedUser}";

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            JsonElement root = doc.RootElement;
            Assert.AreEqual(expectedUser, root.GetProperty("user").GetString());
            Assert.AreEqual(expectedDomain, root.GetProperty("domain").GetString());
            Assert.AreEqual(expectedFullName, root.GetProperty("full_name").GetString());
        }

        [TestMethod]
        public async Task EnvPlugin_ReturnsSerializedEnvironmentVariablesIncludingPath()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("env");
            using var job = MakeJob("env");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Dictionary<string, string>? vars = JsonSerializer.Deserialize<Dictionary<string, string>>(response.user_output);
            Assert.IsNotNull(vars);
            Assert.IsTrue(vars.Keys.Any(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase)));
        }

        [TestMethod]
        public async Task UptimePlugin_ReturnsStructuredCurrentTimeAndUptime()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("uptime");
            using var job = MakeJob("uptime");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            JsonElement root = doc.RootElement;
            string? currentTimeUtc = root.GetProperty("current_time_utc").GetString();
            Assert.IsFalse(string.IsNullOrEmpty(currentTimeUtc));
            Assert.IsTrue(
                DateTimeOffset.TryParse(currentTimeUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _),
                $"Expected valid ISO 8601 timestamp, got '{currentTimeUtc}'.");
            Assert.IsTrue(root.GetProperty("uptime_ms").GetInt64() >= 0);
            Assert.IsTrue(root.GetProperty("days").GetInt32() >= 0);
            int hours = root.GetProperty("hours").GetInt32();
            int minutes = root.GetProperty("minutes").GetInt32();
            int seconds = root.GetProperty("seconds").GetInt32();
            Assert.IsTrue(hours >= 0 && hours < 24);
            Assert.IsTrue(minutes >= 0 && minutes < 60);
            Assert.IsTrue(seconds >= 0 && seconds < 60);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task DrivesPlugin_AlwaysReturnsStructuredDriveJsonList(bool prettyOutput)
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("drives", prettyOutput: prettyOutput);
            using var job = MakeJob("drives", taskId: "drv-1");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.IsTrue(doc.RootElement.GetArrayLength() > 0, "Expected at least one drive in JSON output.");

            bool foundReadyDrive = false;
            foreach (JsonElement drive in doc.RootElement.EnumerateArray())
            {
                Assert.IsFalse(string.IsNullOrEmpty(drive.GetProperty("name").GetString()));
                Assert.IsFalse(string.IsNullOrEmpty(drive.GetProperty("type").GetString()));
                Assert.AreEqual(JsonValueKind.String, drive.GetProperty("label").ValueKind);
                Assert.AreEqual(JsonValueKind.String, drive.GetProperty("format").ValueKind);
                long freeBytes = drive.GetProperty("free_bytes").GetInt64();
                long totalBytes = drive.GetProperty("total_bytes").GetInt64();
                bool isReady = drive.GetProperty("is_ready").GetBoolean();
                Assert.IsTrue(freeBytes >= 0);
                Assert.IsTrue(totalBytes >= 0);
                if (isReady && totalBytes > 0)
                {
                    foundReadyDrive = true;
                }
            }

            Assert.IsTrue(foundReadyDrive, "Expected at least one ready drive with total_bytes > 0.");
        }

        [TestMethod]
        public async Task PsPlugin_IncludesCurrentProcessInProcessTaskResponseAndUserOutputJson()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("ps");
            using var job = MakeJob("ps");
            int currentPid = Environment.ProcessId;

            // Act
            await plugin.Execute(job);
            ProcessTaskResponse? response = JsonSerializer.Deserialize<ProcessTaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Assert.IsNotNull(response.processes);
            Assert.IsTrue(
                response.processes.Any(p => p.process_id == currentPid),
                $"Expected current process PID {currentPid} in ps ProcessTaskResponse.processes.");

            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
            bool foundInJson = false;
            foreach (JsonElement proc in doc.RootElement.EnumerateArray())
            {
                int pid = proc.GetProperty("process_id").GetInt32();
                _ = proc.GetProperty("parent_process_id").GetInt32();
                Assert.AreEqual(JsonValueKind.String, proc.GetProperty("name").ValueKind);
                _ = proc.GetProperty("start_time").GetInt64();
                Assert.AreEqual(JsonValueKind.String, proc.GetProperty("description").ValueKind);
                if (pid == currentPid)
                {
                    foundInJson = true;
                }
            }

            Assert.IsTrue(foundInJson, $"Expected current process PID {currentPid} in ps user_output JSON.");
        }

        [TestMethod]
        public async Task IfconfigPlugin_ReturnsStructuredNetworkInterfaceDetails()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("ifconfig");
            using var job = MakeJob("ifconfig");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.IsTrue(doc.RootElement.GetArrayLength() > 0, "Expected at least one network interface.");

            foreach (JsonElement iface in doc.RootElement.EnumerateArray())
            {
                Assert.AreEqual(JsonValueKind.String, iface.GetProperty("name").ValueKind);
                Assert.AreEqual(JsonValueKind.String, iface.GetProperty("description").ValueKind);
                Assert.AreEqual(JsonValueKind.String, iface.GetProperty("type").ValueKind);
                Assert.AreEqual(JsonValueKind.String, iface.GetProperty("status").ValueKind);
                Assert.AreEqual(JsonValueKind.String, iface.GetProperty("mac_address").ValueKind);
                Assert.AreEqual(JsonValueKind.Array, iface.GetProperty("ipv4_addresses").ValueKind);
                Assert.AreEqual(JsonValueKind.Array, iface.GetProperty("ipv6_addresses").ValueKind);
                Assert.AreEqual(JsonValueKind.Array, iface.GetProperty("subnet_masks").ValueKind);
                Assert.AreEqual(JsonValueKind.Array, iface.GetProperty("gateways").ValueKind);
                Assert.AreEqual(JsonValueKind.Array, iface.GetProperty("dns_servers").ValueKind);
            }
        }

        [TestMethod]
        public async Task NetstatPlugin_ReturnsStructuredTcpConnectionsOrPlatformError()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("netstat");
            using var job = MakeJob("netstat");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);

            if (!OperatingSystem.IsWindows())
            {
                Assert.AreEqual("error", response.status);
                Assert.AreEqual("unsupported_platform", doc.RootElement.GetProperty("code").GetString());
                Assert.IsFalse(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
                return;
            }

            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
            foreach (JsonElement conn in doc.RootElement.EnumerateArray())
            {
                Assert.AreEqual("TCP", conn.GetProperty("protocol").GetString());
                Assert.IsFalse(string.IsNullOrEmpty(conn.GetProperty("local_address").GetString()));
                Assert.IsTrue(conn.GetProperty("local_port").GetInt32() >= 0);
                Assert.IsFalse(string.IsNullOrEmpty(conn.GetProperty("remote_address").GetString()));
                Assert.IsTrue(conn.GetProperty("remote_port").GetInt32() >= 0);
                Assert.IsFalse(string.IsNullOrEmpty(conn.GetProperty("state").GetString()));
                Assert.IsTrue(conn.GetProperty("pid").GetInt32() >= 0);
            }
        }
    }
}
