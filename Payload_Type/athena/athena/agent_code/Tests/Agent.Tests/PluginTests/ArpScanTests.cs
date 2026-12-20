using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class ArpScanTests
    {
        private static ServerJob MakeJob(object parameters, string taskId = "arp-1") =>
            new(new ServerTask
            {
                id = taskId,
                command = "arp-scan",
                parameters = JsonSerializer.Serialize(parameters),
            });

        private static IPlugin CreateMockedPlugin(
            TestMessageManager mm,
            Func<IPAddress, CancellationToken, ArpEntryOutput?> probe)
        {
            Type pluginType = typeof(Ipv4CidrRange).Assembly
                .GetTypes()
                .Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));

            return (IPlugin)Activator.CreateInstance(
                pluginType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, probe },
                culture: null)!;
        }

        private static List<TaskResponse> ParseResponses(TestMessageManager mm) =>
            mm.taskResponses
                .Select(raw => JsonSerializer.Deserialize<TaskResponse>(raw)!)
                .ToList();

        private static List<JsonDocument> ParseNdJsonLines(TestMessageManager mm)
        {
            var docs = new List<JsonDocument>();
            foreach (TaskResponse resp in ParseResponses(mm))
            {
                if (string.IsNullOrWhiteSpace(resp.user_output))
                {
                    continue;
                }

                foreach (string line in resp.user_output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    docs.Add(JsonDocument.Parse(line));
                }
            }

            return docs;
        }

        [TestMethod]
        public void Ipv4CidrRange_ValidInputs_ParsesAndEnumeratesExpectedAddresses()
        {
            Assert.IsTrue(Ipv4CidrRange.TryParse("127.0.0.1/30", out Ipv4CidrRange masked));
            string[] maskedIps = masked.EnumerateAddresses().Select(ip => ip.ToString()).ToArray();
            CollectionAssert.AreEqual(
                new[] { "127.0.0.0", "127.0.0.1", "127.0.0.2", "127.0.0.3" },
                maskedIps);

            Assert.IsTrue(Ipv4CidrRange.TryParse("10.0.0.5", out Ipv4CidrRange single));
            CollectionAssert.AreEqual(new[] { "10.0.0.5" }, single.EnumerateAddresses().Select(ip => ip.ToString()).ToArray());

            Assert.IsTrue(Ipv4CidrRange.TryParse("192.168.1.42/24", out Ipv4CidrRange slash24));
            Assert.AreEqual(256, slash24.EnumerateAddresses().Count());
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("   ")]
        [DataRow("zzz")]
        [DataRow("192.168.1.0/33")]
        [DataRow("192.168.1.0/-1")]
        [DataRow("fe80::/64")]
        [DataRow("::1/128")]
        [DataRow("12345")]
        [DataRow("192.168.1.0/24/16")]
        public void Ipv4CidrRange_InvalidInputs_ReturnsFalseWithoutThrowing(string input)
        {
            Assert.IsFalse(Ipv4CidrRange.TryParse(input, out _));
        }

        [TestMethod]
        public async Task Execute_ValidCidr_EmitsAliveHostsAsNdJsonAndCompletes()
        {
            // Arrange
            var mm = new TestMessageManager();
            var probed = new ConcurrentBag<string>();
            IPlugin plugin = CreateMockedPlugin(mm, (ip, _) =>
            {
                string ipText = ip.ToString();
                probed.Add(ipText);
                return ipText == "192.168.10.2"
                    ? new ArpEntryOutput { Ip = ipText, Mac = "AA-BB-CC-DD-EE-FF", Status = "alive" }
                    : null;
            });

            using var job = MakeJob(new Dictionary<string, object> { ["cidr"] = "192.168.10.1/30", ["timeout"] = 10 });

            // Act
            await plugin.Execute(job);

            // Assert
            Assert.AreEqual(4, probed.Count);
            List<TaskResponse> responses = ParseResponses(mm);
            Assert.IsTrue(responses.Any(r => r.completed && string.IsNullOrEmpty(r.status)));

            List<JsonDocument> records = ParseNdJsonLines(mm);
            try
            {
                Assert.AreEqual(1, records.Count);
                Assert.AreEqual("192.168.10.2", records[0].RootElement.GetProperty("ip").GetString());
                Assert.AreEqual("AA-BB-CC-DD-EE-FF", records[0].RootElement.GetProperty("mac").GetString());
                Assert.AreEqual("alive", records[0].RootElement.GetProperty("status").GetString());
            }
            finally
            {
                foreach (JsonDocument doc in records)
                {
                    doc.Dispose();
                }
            }
        }

        [TestMethod]
        [DataRow("fe80::/64", "invalid_cidr")]
        [DataRow("zzz", "invalid_cidr")]
        [DataRow("", "invalid_cidr")]
        public async Task Execute_InvalidCidr_ReturnsErrorWithInvalidCidrCode(string cidr, string expectedCode)
        {
            var mm = new TestMessageManager();
            IPlugin plugin = CreateMockedPlugin(mm, (_, _) => null);
            using var job = MakeJob(new Dictionary<string, object> { ["cidr"] = cidr });

            await plugin.Execute(job);

            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreEqual("error", resp.status);
            using JsonDocument doc = JsonDocument.Parse(resp.user_output);
            Assert.AreEqual(expectedCode, doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        [DataRow("0")]
        [DataRow("-5")]
        [DataRow("abc")]
        public async Task Execute_InvalidTimeout_ReturnsInvalidTimeoutError(string timeout)
        {
            var mm = new TestMessageManager();
            IPlugin plugin = CreateMockedPlugin(mm, (_, _) => null);
            using var job = MakeJob(new Dictionary<string, object>
            {
                ["cidr"] = "192.168.1.0/30",
                ["timeout"] = timeout,
            });

            await plugin.Execute(job);

            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreEqual("error", resp.status);
            using JsonDocument doc = JsonDocument.Parse(resp.user_output);
            Assert.AreEqual("invalid_timeout", doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task Execute_TimeoutExpires_CancelsLongScanAndCompletes()
        {
            // Arrange — /16 would take forever without timeout cancellation
            var mm = new TestMessageManager();
            IPlugin plugin = CreateMockedPlugin(mm, (_, ct) =>
            {
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                return null;
            });

            using var job = MakeJob(new Dictionary<string, object>
            {
                ["cidr"] = "10.20.0.0/16",
                ["timeout"] = 1,
            });

            // Act
            var sw = Stopwatch.StartNew();
            await plugin.Execute(job);
            sw.Stop();

            // Assert
            Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected timeout to stop scan quickly, took {sw.Elapsed}.");
            List<TaskResponse> responses = ParseResponses(mm);
            Assert.IsTrue(responses.Any(r => r.completed && string.IsNullOrEmpty(r.status)));
        }

        [TestMethod]
        public async Task Execute_JobCancelled_StopsScanAndCompletes()
        {
            var mm = new TestMessageManager();
            using var probeStarted = new ManualResetEventSlim(false);
            IPlugin plugin = CreateMockedPlugin(mm, (_, ct) =>
            {
                probeStarted.Set();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
                return null;
            });

            using var job = MakeJob(new Dictionary<string, object>
            {
                ["cidr"] = "10.30.0.0/16",
                ["timeout"] = 60,
            });

            Task execTask = plugin.Execute(job);
            Assert.IsTrue(probeStarted.Wait(TimeSpan.FromSeconds(3)), "Probe never started.");

            var sw = Stopwatch.StartNew();
            job.cancellationtokensource.Cancel();
            await execTask;
            sw.Stop();

            Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected job cancel to stop scan quickly, took {sw.Elapsed}.");
            Assert.IsTrue(ParseResponses(mm).Any(r => r.completed));
        }

        [TestMethod]
        public async Task Execute_WindowsNativeSendArp_ResolvesLocalInterfaceMac()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Native SendARP test only runs on Windows.");
            }

            IPAddress? localIpv4 = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ni => ni.OperationalStatus == OperationalStatus.Up
                    && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && ni.GetPhysicalAddress().GetAddressBytes().Length == 6)
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Select(ua => ua.Address)
                .FirstOrDefault(addr => addr.AddressFamily == AddressFamily.InterNetwork);

            if (localIpv4 is null)
            {
                Assert.Inconclusive("No active non-loopback IPv4 interface found on this host.");
            }

            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("arp-scan");
            Assert.IsNotNull(plugin, "Failed to load arp-scan plugin.");

            using var job = MakeJob(new Dictionary<string, object>
            {
                ["cidr"] = $"{localIpv4}/32",
                ["timeout"] = 5,
            });

            await plugin.Execute(job);

            List<JsonDocument> records = ParseNdJsonLines(mm);
            try
            {
                Assert.AreEqual(1, records.Count, $"Expected SendARP to resolve local interface {localIpv4}.");
                Assert.AreEqual(localIpv4.ToString(), records[0].RootElement.GetProperty("ip").GetString());
                Assert.AreEqual("alive", records[0].RootElement.GetProperty("status").GetString());
                string? mac = records[0].RootElement.GetProperty("mac").GetString();
                Assert.IsFalse(string.IsNullOrWhiteSpace(mac));
                Assert.AreNotEqual("00-00-00-00-00-00", mac);
            }
            finally
            {
                foreach (JsonDocument doc in records)
                {
                    doc.Dispose();
                }
            }
        }
    }
}
