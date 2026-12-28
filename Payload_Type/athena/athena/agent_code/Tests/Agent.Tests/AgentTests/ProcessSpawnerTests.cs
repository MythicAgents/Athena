extern alias LinuxManagers;
extern alias WindowsManagers;

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Agent.Tests.TestClasses;
using LinuxProcessSpawner = LinuxManagers::Agent.Utilities.ProcessSpawner;
using WindowsNative = WindowsManagers::Agent.Utilities.Native;
using WindowsProcessSpawner = WindowsManagers::Agent.Utilities.ProcessSpawner;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class ProcessSpawnerTests
    {
        private static async Task WaitForTaskCompletionAsync(TestMessageManager messageManager, string taskId, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (IsTaskCompleted(messageManager, taskId))
                {
                    return;
                }

                await Task.Delay(25);
            }

            Assert.Fail($"Timed out waiting for task '{taskId}' to complete.");
        }

        private static bool IsTaskCompleted(TestMessageManager messageManager, string taskId)
        {
            foreach (string raw in messageManager.taskResponses.ToArray())
            {
                TaskResponse? parsed = JsonSerializer.Deserialize<TaskResponse>(raw);
                if (parsed is not null && parsed.task_id == taskId && parsed.completed)
                {
                    return true;
                }
            }

            return false;
        }

        private static string GetStreamedText(TestMessageManager messageManager)
        {
            var sb = new StringBuilder();
            foreach (JsonDocument doc in messageManager.GetNdJsonDocuments())
            {
                using (doc)
                {
                    if (doc.RootElement.TryGetProperty("text", out JsonElement textElement))
                    {
                        sb.Append(textElement.GetString());
                    }
                }
            }

            return sb.ToString();
        }

        [TestMethod]
        public async Task WindowsSpawner_EmptyCommandLine_ReturnsFalse()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Inconclusive("Windows-only test.");
            }

            using var spawner = new WindowsProcessSpawner(new TestMessageManager(), new TestLogger());
            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "win-empty",
                commandline = "   ",
                output = true
            });

            Assert.IsFalse(spawned);
            Assert.IsFalse(spawner.TryGetHandle("win-empty", out _));
        }

        [TestMethod]
        public async Task WindowsSpawner_SpawnWithOutput_CapturesStdoutAndReleasesHandle()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Inconclusive("Windows-only test.");
            }

            var messageManager = new TestMessageManager();
            using var spawner = new WindowsProcessSpawner(messageManager, new TestLogger());

            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "win-output",
                commandline = "cmd.exe /c echo hello-athena-win",
                output = true
            });

            Assert.IsTrue(spawned);
            await WaitForTaskCompletionAsync(messageManager, "win-output");
            StringAssert.Contains(GetStreamedText(messageManager), "hello-athena-win");
            Assert.IsFalse(spawner.TryGetHandle("win-output", out _));
        }

        [TestMethod]
        public async Task WindowsSpawner_SpawnWithSpoofedParentAndOutput_ObservesEofAndCompletes()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Inconclusive("Windows-only test.");
            }

            var messageManager = new TestMessageManager();
            using var spawner = new WindowsProcessSpawner(messageManager, new TestLogger());

            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "win-ppid-output",
                commandline = "cmd.exe /c echo parent-spoof-eof-ok",
                parent = Environment.ProcessId,
                output = true
            });

            Assert.IsTrue(spawned);
            await WaitForTaskCompletionAsync(messageManager, "win-ppid-output");
            StringAssert.Contains(GetStreamedText(messageManager), "parent-spoof-eof-ok");
        }

        [TestMethod]
        public async Task WindowsSpawner_SpawnWithSpoofedCommandLine_ExecutesRealCommand()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("64-bit Windows-only test.");
            }

            var messageManager = new TestMessageManager();
            using var spawner = new WindowsProcessSpawner(messageManager, new TestLogger());

            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "win-spoof-ok",
                commandline = "cmd.exe /c echo real-cmd-ok",
                spoofedcommandline = "cmd.exe /c echo decoy-placeholder-command-line-padding",
                output = true
            });

            Assert.IsTrue(spawned);
            await WaitForTaskCompletionAsync(messageManager, "win-spoof-ok");

            string output = GetStreamedText(messageManager);
            StringAssert.Contains(output, "real-cmd-ok");
            Assert.IsFalse(output.Contains("decoy-placeholder", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task WindowsSpawner_SpoofedCommandLineShorterThanReal_AbortsAndReturnsFalse()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !Environment.Is64BitProcess)
            {
                Assert.Inconclusive("64-bit Windows-only test.");
            }

            var messageManager = new TestMessageManager();
            using var spawner = new WindowsProcessSpawner(messageManager, new TestLogger());

            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "win-spoof-fail",
                commandline = "cmd.exe /c echo this-real-command-is-much-longer-than-the-spoofed-one",
                spoofedcommandline = "cmd.exe /c echo short",
                output = true
            });

            Assert.IsFalse(spawned);
            Assert.IsFalse(spawner.TryGetHandle("win-spoof-fail", out _));
            Assert.AreEqual(0, messageManager.taskResponses.Count);
        }

        [TestMethod]
        public async Task WindowsSpawner_SpawnSuspended_ExposesValidHandle()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.Inconclusive("Windows-only test.");
            }

            using var spawner = new WindowsProcessSpawner(new TestMessageManager(), new TestLogger());

            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "win-suspended",
                commandline = "cmd.exe /c exit 0",
                suspended = true,
                output = true
            });

            Assert.IsTrue(spawned);
            Assert.IsTrue(spawner.TryGetHandle("win-suspended", out var handle));
            Assert.IsNotNull(handle);
            Assert.IsFalse(handle.IsInvalid);
            Assert.IsFalse(handle.IsClosed);

            WindowsNative.TerminateProcess(handle.DangerousGetHandle(), 0);
        }

        [TestMethod]
        public async Task LinuxSpawner_EmptyCommandLine_ReturnsFalse()
        {
            using var spawner = new LinuxProcessSpawner(new TestMessageManager(), new TestLogger());
            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "lin-empty",
                commandline = "   ",
                output = true
            });

            Assert.IsFalse(spawned);
            Assert.IsFalse(spawner.TryGetHandle("lin-empty", out _));
        }

        [TestMethod]
        public async Task LinuxSpawner_SpawnWithQuotedArgument_PreservesArgumentAndCleansUp()
        {
            var messageManager = new TestMessageManager();
            using var spawner = new LinuxProcessSpawner(messageManager, new TestLogger());

            string command = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? "powershell.exe -NoProfile -Command \"Write-Output 'hello from linux spawner'\""
                : "/bin/sh -c \"echo 'hello from linux spawner'\"";

            bool spawned = await spawner.Spawn(new SpawnOptions
            {
                task_id = "lin-output",
                commandline = command,
                output = true
            });

            Assert.IsTrue(spawned);
            await WaitForTaskCompletionAsync(messageManager, "lin-output", timeoutMs: 10000);
            StringAssert.Contains(GetStreamedText(messageManager), "hello from linux spawner");
            Assert.IsFalse(spawner.TryGetHandle("lin-output", out _));
        }

        [TestMethod]
        public void LinuxSpawner_ParseCommandLine_StripsOuterQuotesAndPreservesNestedQuotesAndEscapes()
        {
            CollectionAssert.AreEqual(Array.Empty<string>(), LinuxProcessSpawner.ParseCommandLine(string.Empty));
            CollectionAssert.AreEqual(Array.Empty<string>(), LinuxProcessSpawner.ParseCommandLine("   \t  "));

            CollectionAssert.AreEqual(
                new[] { "/bin/sh", "-c", "echo 'hello from linux spawner'" },
                LinuxProcessSpawner.ParseCommandLine("/bin/sh -c \"echo 'hello from linux spawner'\""));

            CollectionAssert.AreEqual(
                new[] { "/bin/sh", "-c", "echo \"hello world\"" },
                LinuxProcessSpawner.ParseCommandLine("/bin/sh -c 'echo \"hello world\"'"));

            CollectionAssert.AreEqual(
                new[] { "/Applications/My App/bin", "--flag", "value with spaces" },
                LinuxProcessSpawner.ParseCommandLine("\"/Applications/My App/bin\" --flag \"value with spaces\""));

            CollectionAssert.AreEqual(
                new[] { "echo", "a\"b\\c", "" },
                LinuxProcessSpawner.ParseCommandLine("echo \"a\\\"b\\\\c\" \"\""));

            CollectionAssert.AreEqual(
                new[] { "ls", "/tmp/my dir", "" },
                LinuxProcessSpawner.ParseCommandLine("ls /tmp/my\\ dir ''"));
        }
    }
}
