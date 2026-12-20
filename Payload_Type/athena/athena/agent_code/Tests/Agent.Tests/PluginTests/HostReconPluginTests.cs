using System.Runtime.InteropServices;
using System.Text;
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
        public async Task PsPlugin_IncludesCurrentProcessInProcessTaskResponseAndUserOutputJson()
        {
            // Arrange
            var (plugin, mm, _) = LoadPlugin("ps");
            using var job = MakeJob("ps");
            int currentPid = Environment.ProcessId;

            // Act
            await plugin.Execute(job);
            string rawWireJson = mm.GetRecentOutput();
            ProcessTaskResponse? response = JsonSerializer.Deserialize<ProcessTaskResponse>(rawWireJson);

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Assert.IsNotNull(response.processes);

            using (JsonDocument wireDoc = JsonDocument.Parse(rawWireJson))
            {
                JsonElement wireProcesses = wireDoc.RootElement.GetProperty("processes");
                Assert.AreEqual(JsonValueKind.Array, wireProcesses.ValueKind);
                Assert.IsTrue(wireProcesses.GetArrayLength() > 0);

                foreach (JsonElement wireProc in wireProcesses.EnumerateArray())
                {
                    Assert.IsTrue(
                        wireProc.TryGetProperty("update_deleted", out JsonElement updateDeletedProp),
                        "Expected update_deleted to be serialized in ProcessTaskResponse wire JSON.");
                    Assert.IsTrue(updateDeletedProp.GetBoolean());

                    foreach (string optionalField in new[] { "architecture", "user", "bin_path", "command_line", "signer" })
                    {
                        if (wireProc.TryGetProperty(optionalField, out JsonElement fieldValue))
                        {
                            Assert.AreNotEqual(
                                JsonValueKind.Null,
                                fieldValue.ValueKind,
                                $"Optional field '{optionalField}' should be omitted rather than serialized as null.");
                        }
                    }
                }
            }

            ServerProcessInfo? currentProc = response.processes.FirstOrDefault(p => p.process_id == currentPid);
            Assert.IsNotNull(currentProc, $"Expected current process PID {currentPid} in ps ProcessTaskResponse.processes.");
            Assert.IsTrue(currentProc.update_deleted);
            Assert.IsTrue(currentProc.start_time > 0, $"Expected start_time > 0 for current PID {currentPid}, got {currentProc.start_time}.");
            Assert.IsTrue(currentProc.parent_process_id > 0, $"Expected parent_process_id > 0 for current PID {currentPid}, got {currentProc.parent_process_id}.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(currentProc.bin_path), "Expected bin_path to be populated for current process.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(currentProc.user), "Expected user to be populated for current process.");
            Assert.IsTrue(
                currentProc.user.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase),
                $"Expected user '{currentProc.user}' to contain '{Environment.UserName}'.");

            if (OperatingSystem.IsWindows())
            {
                string expectedArch = ProcessHelper.MapOsArchitecture(RuntimeInformation.ProcessArchitecture);
                Assert.AreEqual(expectedArch, currentProc.architecture);
                Assert.IsFalse(string.IsNullOrWhiteSpace(currentProc.command_line), "Expected command_line to be populated for current process on Windows.");
            }
            else if (OperatingSystem.IsLinux())
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(currentProc.command_line), "Expected command_line to be populated for current process on Linux.");
            }
            else if (OperatingSystem.IsMacOS())
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(currentProc.architecture), "Expected architecture to be populated for current process on macOS.");
            }

            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
            bool foundInJson = false;
            foreach (JsonElement proc in doc.RootElement.EnumerateArray())
            {
                int pid = proc.GetProperty("process_id").GetInt32();
                int ppid = proc.GetProperty("parent_process_id").GetInt32();
                Assert.AreEqual(JsonValueKind.String, proc.GetProperty("name").ValueKind);
                long startTime = proc.GetProperty("start_time").GetInt64();
                Assert.AreEqual(JsonValueKind.String, proc.GetProperty("description").ValueKind);
                if (pid == currentPid)
                {
                    foundInJson = true;
                    Assert.IsTrue(ppid > 0);
                    Assert.IsTrue(startTime > 0);
                    Assert.IsFalse(string.IsNullOrWhiteSpace(proc.GetProperty("bin_path").GetString()));
                    Assert.IsFalse(string.IsNullOrWhiteSpace(proc.GetProperty("user").GetString()));
                    if (OperatingSystem.IsWindows())
                    {
                        Assert.IsFalse(string.IsNullOrWhiteSpace(proc.GetProperty("architecture").GetString()));
                        Assert.IsFalse(string.IsNullOrWhiteSpace(proc.GetProperty("command_line").GetString()));
                    }
                }
            }

            Assert.IsTrue(foundInJson, $"Expected current process PID {currentPid} in ps user_output JSON.");
        }

        [TestMethod]
        public void LinuxProcessHelper_ParsesProcStatPasswdStatusAndCmdlineCorrectly()
        {
            // Arrange
            const string procStat = "cpu  10 20 30 40\nbtime 1700000000\nprocesses 1234\n";
            const string passwd = "# comment\nroot:x:0:0:root:/root:/bin/bash\nalice:x:1000:1000:Alice:/home/alice:/bin/zsh\n";
            const string statLine = "1234 (Web Content (1)) S 42 1234 1234 0 -1 4194304 10 0 0 0 1 2 0 0 20 0 4 0 2500 100000 50 18446744073709551615 0 0 0 0 0 0 0 0 0 0 0 0 17 0 0 0 0 0 0\n";
            const string statusText = "Name:\tWeb Content (1)\nUid:\t0\t1000\t1000\t1000\nGid:\t1000\t1000\t1000\t1000\n";
            byte[] cmdlineBytes = Encoding.UTF8.GetBytes("/usr/bin/app\0--flag\0value with spaces\0");

            // Act
            long btime = LinuxProcessHelper.ParseBootTimeSeconds(procStat);
            Dictionary<uint, string> users = LinuxProcessHelper.ParsePasswd(passwd);
            bool parsedStat = LinuxProcessHelper.TryParseProcStat(statLine, out string comm, out int ppid, out ulong startTicks);
            bool parsedUid = LinuxProcessHelper.TryParseProcStatusUid(statusText, out uint uid);
            string? cmdline = LinuxProcessHelper.FormatCmdline(cmdlineBytes);
            string? emptyCmdline = LinuxProcessHelper.FormatCmdline(ReadOnlySpan<byte>.Empty);
            long startTimeMs = LinuxProcessHelper.ComputeStartTimeMs(btime, startTicks, 100);

            // Assert
            Assert.AreEqual(1700000000L, btime);
            Assert.AreEqual("root", users[0]);
            Assert.AreEqual("alice", users[1000]);
            Assert.IsTrue(parsedStat);
            Assert.AreEqual("Web Content (1)", comm);
            Assert.AreEqual(42, ppid);
            Assert.AreEqual(2500UL, startTicks);
            Assert.AreEqual(1700000025000L, startTimeMs);
            Assert.IsTrue(parsedUid);
            Assert.AreEqual(1000u, uid);
            Assert.AreEqual("/usr/bin/app --flag value with spaces", cmdline);
            Assert.IsNull(emptyCmdline);
        }

        [TestMethod]
        public void NativeProcessStructs_MatchExpectedNativeLayouts()
        {
            // Arrange & Act
            int processEntrySize = Marshal.SizeOf<PROCESSENTRY32W>();
            int unicodeStringSize = Marshal.SizeOf<UNICODE_STRING>();
            int procBsdInfoSize = Marshal.SizeOf<ProcBsdInfo>();
            int darwinPasswdSize = Marshal.SizeOf<DarwinPasswd>();

            // Assert
            Assert.AreEqual(IntPtr.Size == 8 ? 568 : 556, processEntrySize);
            Assert.AreEqual(IntPtr.Size == 8 ? 16 : 8, unicodeStringSize);
            Assert.AreEqual(136, procBsdInfoSize);
            if (IntPtr.Size == 8)
            {
                Assert.AreEqual(72, darwinPasswdSize);
            }

            Assert.AreEqual("x64", ProcessHelper.MapMachineArchitecture(WindowsNativeMethods.ImageFileMachineAmd64));
            Assert.AreEqual("x86", ProcessHelper.MapMachineArchitecture(WindowsNativeMethods.ImageFileMachineI386));
            Assert.AreEqual("arm64", ProcessHelper.MapMachineArchitecture(WindowsNativeMethods.ImageFileMachineArm64));
            Assert.AreEqual(1700000000500L, MacOsProcessHelper.ComputeStartTimeMs(1700000000UL, 500_000UL));
            Assert.AreEqual("arm64", MacOsProcessHelper.MapProcessArchitecture(0x02, Architecture.Arm64));
            Assert.AreEqual("x64", MacOsProcessHelper.MapProcessArchitecture(0x02 | 0x20000, Architecture.Arm64));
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
