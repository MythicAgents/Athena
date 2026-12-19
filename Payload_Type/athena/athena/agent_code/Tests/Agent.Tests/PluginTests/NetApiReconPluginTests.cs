using System.Reflection;
using System.Text;
using System.Text.Json;
using get_sessions;
using get_shares;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class NetApiReconPluginTests
    {
        private static Type GetPluginType(string assemblyName)
        {
            Assembly asm = Assembly.Load($"{assemblyName}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            return asm.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
        }

        private static ServerJob MakeJob(string command, object parameters, string taskId)
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private static List<TaskResponse> ParseResponses(TestMessageManager mm) =>
            mm.taskResponses.Select(json => JsonSerializer.Deserialize<TaskResponse>(json)!).ToList();

        [TestMethod]
        public async Task GetSessionsPlugin_EnumeratesHostsAndTargetListAndValidatesInputs()
        {
            // Arrange
            var queried = new List<string>();
            var mm = new TestMessageManager();
            var plugin = (IPlugin)Activator.CreateInstance(
                GetPluginType("get-sessions"),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[]
                {
                    mm,
                    new Func<string, IReadOnlyList<SessionRecord>>(host =>
                    {
                        queried.Add(host);
                        return new[]
                        {
                            new SessionRecord(@"\\10.0.0.25", "alice", 120, 5),
                        };
                    }),
                    0,
                },
                culture: null)!;

            // Missing hosts / empty targetlist
            using var emptyArgs = MakeJob("get-sessions", new Dictionary<string, string>(), "gs-0");
            await plugin.Execute(emptyArgs);
            TaskResponse? errNoTargets = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(errNoTargets);
            Assert.AreEqual("error", errNoTargets.status);
            Assert.AreEqual("No targets provided.", errNoTargets.user_output);

            using var emptyFile = MakeJob("get-sessions", new Dictionary<string, string> { ["targetlist"] = "" }, "gs-1");
            await plugin.Execute(emptyFile);
            TaskResponse? errEmptyFile = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(errEmptyFile);
            Assert.AreEqual("error", errEmptyFile.status);
            StringAssert.Contains(errEmptyFile.user_output, "contained no data");

            // CSV hosts with whitespace
            int beforeCsv = mm.taskResponses.Count;
            using var csvJob = MakeJob("get-sessions", new Dictionary<string, string> { ["hosts"] = "dc01, fs01 " }, "gs-2");
            await plugin.Execute(csvJob);

            CollectionAssert.AreEqual(new[] { "dc01", "fs01" }, queried);
            List<TaskResponse> csvResponses = ParseResponses(mm).Skip(beforeCsv).ToList();
            Assert.AreEqual(3, csvResponses.Count);
            StringAssert.Contains(csvResponses[0].user_output, "Sessions for: dc01");
            StringAssert.Contains(csvResponses[0].user_output, "Username: alice");
            StringAssert.Contains(csvResponses[0].user_output, @"From: \\10.0.0.25");
            StringAssert.Contains(csvResponses[1].user_output, "Sessions for: fs01");
            Assert.IsTrue(csvResponses[2].completed);
            Assert.AreEqual("Execution Finished.", csvResponses[2].user_output);

            // Base64 targetlist with mixed line endings and blank lines
            queried.Clear();
            string fileB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("srv-a\r\n\nsrv-b\n"));
            using var fileJob = MakeJob("get-sessions", new Dictionary<string, string> { ["targetlist"] = fileB64 }, "gs-3");
            await plugin.Execute(fileJob);
            CollectionAssert.AreEqual(new[] { "srv-a", "srv-b" }, queried);
        }

        [TestMethod]
        public async Task GetSharesPlugin_EnumeratesHostsAndTargetListAndFormatsOutput()
        {
            // Arrange
            var queried = new List<string>();
            var mm = new TestMessageManager();
            var plugin = (IPlugin)Activator.CreateInstance(
                GetPluginType("get-shares"),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[]
                {
                    mm,
                    new Func<string, IReadOnlyList<ShareRecord>>(host =>
                    {
                        queried.Add(host);
                        if (host == "broken-host")
                        {
                            throw new InvalidOperationException("rpc-failure");
                        }

                        return new[]
                        {
                            new ShareRecord("ADMIN$", 2147483648, "Remote Admin"),
                            new ShareRecord("SYSVOL", 0, "Logon server share"),
                        };
                    }),
                },
                culture: null)!;

            // Empty targetlist & missing hosts
            using var emptyFile = MakeJob("get-shares", new Dictionary<string, string> { ["targetlist"] = "" }, "gsh-0");
            await plugin.Execute(emptyFile);
            TaskResponse? emptyResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(emptyResp);
            Assert.AreEqual("error", emptyResp.status);
            Assert.AreEqual("No hosts specified.", emptyResp.user_output);

            using var missingHosts = MakeJob("get-shares", new Dictionary<string, string>(), "gsh-1");
            await plugin.Execute(missingHosts);
            TaskResponse? missingResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingResp);
            Assert.AreEqual("error", missingResp.status);
            Assert.AreEqual("No hosts found.", missingResp.user_output);

            // Multi-host including one failing host
            int beforeMulti = mm.taskResponses.Count;
            string listB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("dc01\r\nbroken-host\n"));
            using var listJob = MakeJob("get-shares", new Dictionary<string, string> { ["targetlist"] = listB64 }, "gsh-2");
            await plugin.Execute(listJob);

            CollectionAssert.AreEqual(new[] { "dc01", "broken-host" }, queried);
            List<TaskResponse> responses = ParseResponses(mm).Skip(beforeMulti).ToList();
            Assert.AreEqual(3, responses.Count);
            StringAssert.Contains(responses[0].user_output, "List of Shares on dc01:");
            StringAssert.Contains(responses[0].user_output, "ADMIN$");
            StringAssert.Contains(responses[0].user_output, "SYSVOL");
            StringAssert.Contains(responses[1].user_output, "broken-host");
            StringAssert.Contains(responses[1].user_output, "rpc-failure");
            Assert.IsTrue(responses[2].completed);
            Assert.AreEqual("Finished executing.", responses[2].user_output);
        }

        [TestMethod]
        public async Task GetSharesPlugin_OnWindows_SmokeTestAgainstLocalhost()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("get-shares uses Windows Netapi32.dll.");
                return;
            }

            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("get-shares");
            Assert.IsNotNull(plugin, "Failed to load get-shares plugin.");

            using var job = MakeJob("get-shares", new Dictionary<string, string> { ["hosts"] = "127.0.0.1" }, "gsh-local");
            await plugin.Execute(job);

            List<TaskResponse> responses = ParseResponses(mm);
            Assert.IsTrue(responses.Count >= 2);
            StringAssert.Contains(responses[0].user_output, "List of Shares on 127.0.0.1:");
            Assert.IsTrue(responses[^1].completed);
        }

        [TestMethod]
        public async Task GetLocalGroupPlugin_RoutesGroupsAndMembersAndHandlesInvalidArgs()
        {
            // Arrange
            var calls = new List<string>();
            var mm = new TestMessageManager();
            var plugin = (IPlugin)Activator.CreateInstance(
                GetPluginType("get-localgroup"),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[]
                {
                    mm,
                    new Func<string?, List<string>>(host =>
                    {
                        calls.Add($"groups:{host ?? "<local>"}");
                        return new List<string> { "Administrators\t\t\tBuilt-in admins" };
                    }),
                    new Func<string?, string, List<string>>((host, grp) =>
                    {
                        calls.Add($"members:{host ?? "<local>"}:{grp}");
                        return new List<string> { @"CORP\Administrator" };
                    }),
                },
                culture: null)!;

            // Malformed JSON and null payload both return error responses instead of hanging
            using var badJson = new ServerJob(new ServerTask { id = "glg-bad", command = "get-localgroup", parameters = "{bad" });
            await plugin.Execute(badJson);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);
            Assert.IsTrue(badResp.completed);

            using var nullJson = new ServerJob(new ServerTask { id = "glg-null", command = "get-localgroup", parameters = "null" });
            await plugin.Execute(nullJson);
            TaskResponse? nullResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(nullResp);
            Assert.AreEqual("error", nullResp.status);
            Assert.IsTrue(nullResp.completed);

            // Local all groups
            using var localGroups = MakeJob("get-localgroup", new Dictionary<string, string>(), "glg-1");
            await plugin.Execute(localGroups);
            TaskResponse? localGroupsResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(localGroupsResp);
            Assert.IsTrue(localGroupsResp.completed);
            StringAssert.Contains(localGroupsResp.user_output, "Administrators");

            // Remote group members
            using var remoteMembers = MakeJob("get-localgroup", new Dictionary<string, string>
            {
                ["hostname"] = "dc01.corp.local",
                ["group"] = "Administrators",
            }, "glg-2");
            await plugin.Execute(remoteMembers);
            TaskResponse? remoteMembersResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(remoteMembersResp);
            Assert.IsTrue(remoteMembersResp.completed);
            Assert.AreEqual(@"CORP\Administrator", remoteMembersResp.user_output);

            CollectionAssert.AreEqual(
                new[] { "groups:<local>", "members:dc01.corp.local:Administrators" },
                calls);
        }

        [TestMethod]
        public async Task GetLocalGroupPlugin_OnWindows_EnumeratesLocalGroupsAndHandlesMissingGroup()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("get-localgroup uses Windows Netapi32.dll.");
                return;
            }

            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("get-localgroup");
            Assert.IsNotNull(plugin, "Failed to load get-localgroup plugin.");

            // Enumerate all local groups on localhost (or gracefully report ERROR_ACCESS_DENIED in restricted sandboxes)
            using var allGroups = MakeJob("get-localgroup", new Dictionary<string, string>(), "glg-win-1");
            await plugin.Execute(allGroups);
            TaskResponse? allResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(allResp);
            Assert.IsTrue(allResp.completed);
            Assert.IsTrue(
                allResp.user_output.Contains("Administrators", StringComparison.OrdinalIgnoreCase) ||
                allResp.user_output.Contains("NetLocalGroupEnum failed: 5", StringComparison.Ordinal),
                $"Unexpected get-localgroup output: {allResp.user_output}");

            // Query nonexistent group returns NetLocalGroupGetMembers error code cleanly
            using var missingGroup = MakeJob("get-localgroup", new Dictionary<string, string>
            {
                ["group"] = $"NoSuchGroup_{Guid.NewGuid():N}",
            }, "glg-win-2");
            await plugin.Execute(missingGroup);
            TaskResponse? missingResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(missingResp);
            Assert.IsTrue(missingResp.completed);
            StringAssert.Contains(missingResp.user_output, "NetLocalGroupGetMembers failed:");
        }
    }
}
