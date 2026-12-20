using System.Reflection;
using System.Text;
using System.Text.Json;
using get_localgroup;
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

        private static JsonDocument ParseError(TaskResponse? response)
        {
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            return JsonDocument.Parse(response.user_output);
        }

        [TestMethod]
        public async Task GetNetSessionsPlugin_EnumeratesHostsAndTargetListAndValidatesInputs()
        {
            // Arrange
            var queried = new List<string>();
            var mm = new TestMessageManager();
            var plugin = (IPlugin)Activator.CreateInstance(
                GetPluginType("get-net-sessions"),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[]
                {
                    mm,
                    new Func<string, IReadOnlyList<SessionRecord>>(host =>
                    {
                        queried.Add(host);
                        if (host == "broken-host")
                        {
                            throw new InvalidOperationException("rpc-failure");
                        }

                        return new[]
                        {
                            new SessionRecord(@"\\10.0.0.25", "alice", 120, 5),
                        };
                    }),
                    0,
                },
                culture: null)!;

            // Missing hosts / empty targetlist
            using var emptyArgs = MakeJob("get-net-sessions", new Dictionary<string, string>(), "gs-0");
            await plugin.Execute(emptyArgs);
            using (JsonDocument errDoc = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("No targets provided.", errDoc.RootElement.GetProperty("error").GetString());
            }

            using var emptyFile = MakeJob("get-net-sessions", new Dictionary<string, string> { ["targetlist"] = "" }, "gs-1");
            await plugin.Execute(emptyFile);
            using (JsonDocument errDoc = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(errDoc.RootElement.GetProperty("error").GetString(), "contained no data");
            }

            // CSV hosts with whitespace and a failing target in the middle (must continue to remaining targets)
            int beforeCsv = mm.taskResponses.Count;
            using var csvJob = MakeJob("get-net-sessions", new Dictionary<string, string> { ["hosts"] = "dc01, broken-host, fs01 " }, "gs-2");
            await plugin.Execute(csvJob);

            CollectionAssert.AreEqual(new[] { "dc01", "broken-host", "fs01" }, queried);
            List<TaskResponse> csvResponses = ParseResponses(mm).Skip(beforeCsv).ToList();
            Assert.AreEqual(4, csvResponses.Count);
            Assert.IsFalse(csvResponses[0].completed);
            Assert.IsFalse(csvResponses[1].completed);
            Assert.IsFalse(csvResponses[2].completed);
            Assert.IsTrue(csvResponses[3].completed);
            Assert.AreEqual(string.Empty, csvResponses[3].user_output);

            using (JsonDocument host0 = JsonDocument.Parse(csvResponses[0].user_output.Trim()))
            {
                Assert.AreEqual("dc01", host0.RootElement.GetProperty("host").GetString());
                Assert.AreEqual(JsonValueKind.Null, host0.RootElement.GetProperty("error").ValueKind);
                JsonElement sessions = host0.RootElement.GetProperty("sessions");
                Assert.AreEqual(1, sessions.GetArrayLength());
                Assert.AreEqual(0, sessions[0].GetProperty("session_id").GetInt32());
                Assert.AreEqual("alice", sessions[0].GetProperty("username").GetString());
                Assert.AreEqual(@"\\10.0.0.25", sessions[0].GetProperty("client_name").GetString());
                Assert.AreEqual(120u, sessions[0].GetProperty("active_seconds").GetUInt32());
                Assert.AreEqual(5u, sessions[0].GetProperty("idle_seconds").GetUInt32());
            }

            using (JsonDocument host1 = JsonDocument.Parse(csvResponses[1].user_output.Trim()))
            {
                Assert.AreEqual("broken-host", host1.RootElement.GetProperty("host").GetString());
                Assert.AreEqual(0, host1.RootElement.GetProperty("sessions").GetArrayLength());
                Assert.AreEqual("rpc-failure", host1.RootElement.GetProperty("error").GetString());
            }

            using (JsonDocument host2 = JsonDocument.Parse(csvResponses[2].user_output.Trim()))
            {
                Assert.AreEqual("fs01", host2.RootElement.GetProperty("host").GetString());
                Assert.AreEqual(JsonValueKind.Null, host2.RootElement.GetProperty("error").ValueKind);
            }

            // Base64 targetlist with mixed line endings and blank lines
            queried.Clear();
            string fileB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("srv-a\r\n\nsrv-b\n"));
            using var fileJob = MakeJob("get-net-sessions", new Dictionary<string, string> { ["targetlist"] = fileB64 }, "gs-3");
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
            using (JsonDocument errDoc = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("No hosts specified.", errDoc.RootElement.GetProperty("error").GetString());
            }

            using var missingHosts = MakeJob("get-shares", new Dictionary<string, string>(), "gsh-1");
            await plugin.Execute(missingHosts);
            using (JsonDocument errDoc = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("No hosts found.", errDoc.RootElement.GetProperty("error").GetString());
            }

            // Multi-host including one failing host
            int beforeMulti = mm.taskResponses.Count;
            string listB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("dc01\r\nbroken-host\n"));
            using var listJob = MakeJob("get-shares", new Dictionary<string, string> { ["targetlist"] = listB64 }, "gsh-2");
            await plugin.Execute(listJob);

            CollectionAssert.AreEqual(new[] { "dc01", "broken-host" }, queried);
            List<TaskResponse> responses = ParseResponses(mm).Skip(beforeMulti).ToList();
            Assert.AreEqual(3, responses.Count);
            Assert.IsFalse(responses[0].completed);
            Assert.IsFalse(responses[1].completed);
            Assert.IsTrue(responses[2].completed);
            Assert.AreEqual(string.Empty, responses[2].user_output);

            using (JsonDocument dc01 = JsonDocument.Parse(responses[0].user_output.Trim()))
            {
                Assert.AreEqual("dc01", dc01.RootElement.GetProperty("host").GetString());
                Assert.AreEqual(JsonValueKind.Null, dc01.RootElement.GetProperty("error").ValueKind);
                JsonElement shares = dc01.RootElement.GetProperty("shares");
                Assert.AreEqual(2, shares.GetArrayLength());
                Assert.AreEqual("ADMIN$", shares[0].GetProperty("name").GetString());
                Assert.AreEqual(2147483648u, shares[0].GetProperty("type").GetUInt32());
                Assert.AreEqual("Remote Admin", shares[0].GetProperty("remark").GetString());
                Assert.AreEqual("SYSVOL", shares[1].GetProperty("name").GetString());
                Assert.AreEqual(0u, shares[1].GetProperty("type").GetUInt32());
                Assert.AreEqual("Logon server share", shares[1].GetProperty("remark").GetString());
            }

            using (JsonDocument broken = JsonDocument.Parse(responses[1].user_output.Trim()))
            {
                Assert.AreEqual("broken-host", broken.RootElement.GetProperty("host").GetString());
                Assert.AreEqual(0, broken.RootElement.GetProperty("shares").GetArrayLength());
                Assert.AreEqual("rpc-failure", broken.RootElement.GetProperty("error").GetString());
            }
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
            using JsonDocument hostDoc = JsonDocument.Parse(responses[0].user_output.Trim());
            Assert.AreEqual("127.0.0.1", hostDoc.RootElement.GetProperty("host").GetString());
            Assert.AreEqual(JsonValueKind.Array, hostDoc.RootElement.GetProperty("shares").ValueKind);
            Assert.IsTrue(responses[^1].completed);
            Assert.AreEqual(string.Empty, responses[^1].user_output);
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
                    new Func<string?, IReadOnlyList<LocalGroupRecord>>(host =>
                    {
                        calls.Add($"groups:{host ?? "<local>"}");
                        return new[] { new LocalGroupRecord("Administrators", "Built-in admins") };
                    }),
                    new Func<string?, string, IReadOnlyList<string>>((host, grp) =>
                    {
                        calls.Add($"members:{host ?? "<local>"}:{grp}");
                        return new[] { @"CORP\Administrator" };
                    }),
                },
                culture: null)!;

            // Malformed JSON and null payload both return structured error responses
            using var badJson = new ServerJob(new ServerTask { id = "glg-bad", command = "get-localgroup", parameters = "{bad" });
            await plugin.Execute(badJson);
            using (JsonDocument errDoc = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(errDoc.RootElement.GetProperty("error").GetString(), "Failed to parse parameters");
            }

            using var nullJson = new ServerJob(new ServerTask { id = "glg-null", command = "get-localgroup", parameters = "null" });
            await plugin.Execute(nullJson);
            using (JsonDocument errDoc = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("Invalid parameters.", errDoc.RootElement.GetProperty("error").GetString());
            }

            // Local all groups
            using var localGroups = MakeJob("get-localgroup", new Dictionary<string, string>(), "glg-1");
            await plugin.Execute(localGroups);
            TaskResponse? localGroupsResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(localGroupsResp);
            Assert.IsTrue(localGroupsResp.completed);
            using (JsonDocument doc = JsonDocument.Parse(localGroupsResp.user_output))
            {
                Assert.AreEqual(string.Empty, doc.RootElement.GetProperty("host").GetString());
                JsonElement groups = doc.RootElement.GetProperty("groups");
                Assert.AreEqual(1, groups.GetArrayLength());
                Assert.AreEqual("Administrators", groups[0].GetProperty("name").GetString());
                Assert.AreEqual("Built-in admins", groups[0].GetProperty("comment").GetString());
            }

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
            using (JsonDocument doc = JsonDocument.Parse(remoteMembersResp.user_output))
            {
                Assert.AreEqual("dc01.corp.local", doc.RootElement.GetProperty("host").GetString());
                Assert.AreEqual("Administrators", doc.RootElement.GetProperty("group").GetString());
                JsonElement members = doc.RootElement.GetProperty("members");
                Assert.AreEqual(1, members.GetArrayLength());
                Assert.AreEqual(@"CORP\Administrator", members[0].GetString());
            }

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
            using (JsonDocument doc = JsonDocument.Parse(allResp.user_output))
            {
                if (allResp.status == "error")
                {
                    StringAssert.Contains(doc.RootElement.GetProperty("error").GetString(), "NetLocalGroupEnum failed: 5");
                }
                else
                {
                    JsonElement groups = doc.RootElement.GetProperty("groups");
                    Assert.IsTrue(
                        groups.EnumerateArray().Any(g => string.Equals(g.GetProperty("name").GetString(), "Administrators", StringComparison.OrdinalIgnoreCase)),
                        $"Expected Administrators in get-localgroup output: {allResp.user_output}");
                }
            }

            // Query nonexistent group returns structured error cleanly
            using var missingGroup = MakeJob("get-localgroup", new Dictionary<string, string>
            {
                ["group"] = $"NoSuchGroup_{Guid.NewGuid():N}",
            }, "glg-win-2");
            await plugin.Execute(missingGroup);
            using JsonDocument missingErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput()));
            StringAssert.Contains(missingErr.RootElement.GetProperty("error").GetString(), "NetLocalGroupGetMembers failed:");
        }
    }
}
