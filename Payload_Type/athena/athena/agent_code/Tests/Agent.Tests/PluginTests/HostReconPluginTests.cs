using System.Diagnostics;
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
        public async Task PwdPlugin_ReturnsCurrentWorkingDirectory()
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
            Assert.AreEqual(Directory.GetCurrentDirectory(), response.user_output);
        }

        [TestMethod]
        public async Task HostnamePlugin_ReturnsMachineHostName()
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
            Assert.AreEqual(Dns.GetHostName(), response.user_output);
        }

        [TestMethod]
        public async Task WhoamiPlugin_ReturnsDomainAndUserName()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("whoami");
            using var job = MakeJob("whoami");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Assert.AreEqual($"{Environment.UserDomainName}\\{Environment.UserName}", response.user_output);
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
        public async Task UptimePlugin_ReturnsFormattedCurrentTimeAndUptime()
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
            StringAssert.Contains(response.user_output, "Current Time:");
            StringAssert.Contains(response.user_output, "Days");
            StringAssert.Contains(response.user_output, "Hours");
            StringAssert.Contains(response.user_output, "Mins");
            StringAssert.Contains(response.user_output, "Seconds");
        }

        [TestMethod]
        public async Task DrivesPlugin_PrettyOutput_ReturnsValidDriveJsonList()
        {
            // Arrange
            var (prettyPlugin, prettyMm, _) = LoadPlugin("drives", prettyOutput: true);
            using var job = MakeJob("drives", taskId: "drv-1");

            // Act
            await prettyPlugin.Execute(job);
            TaskResponse? prettyResp = JsonSerializer.Deserialize<TaskResponse>(prettyMm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(prettyResp);
            Assert.IsTrue(prettyResp.completed);
            List<DriveObject>? drives = JsonSerializer.Deserialize<List<DriveObject>>(prettyResp.user_output);
            Assert.IsNotNull(drives);
            Assert.IsTrue(drives.Count > 0, "Expected at least one drive in pretty JSON output.");
        }

        [TestMethod]
        public async Task PsPlugin_IncludesCurrentProcessInProcessTaskResponse()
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
                $"Expected current process PID {currentPid} in ps output.");
        }

        [TestMethod]
        public async Task IfconfigPlugin_ReturnsNetworkInterfaceDetails()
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
            StringAssert.Contains(response.user_output, "Description:");
            StringAssert.Contains(response.user_output, "Addresses:");
            StringAssert.Contains(response.user_output, "Default Gateway:");
        }

        [TestMethod]
        public async Task NetstatPlugin_OnWindows_ReturnsTcpTableHeader()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("netstat uses Windows iphlpapi.dll.");
                return;
            }

            // Arrange
            var (plugin, mm, _) = LoadPlugin("netstat");
            using var job = MakeJob("netstat");

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            StringAssert.StartsWith(response.user_output, "Proto Local Address Foreign Address State PID");
        }
    }
}
