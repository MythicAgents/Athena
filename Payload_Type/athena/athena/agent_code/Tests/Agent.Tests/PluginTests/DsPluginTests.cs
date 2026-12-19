using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Agent.Managers;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class DsPluginTests
    {
        private sealed class FakeLdapSession : ILdapSession
        {
            public bool Bound { get; private set; }
            public bool Disposed { get; private set; }
            public Exception? BindException { get; set; }
            public Exception? SearchException { get; set; }
            public List<SearchRequest> Requests { get; } = new();
            public object SearchResult { get; set; } = Array.Empty<object>();

            public void Bind()
            {
                if (BindException is not null)
                {
                    throw BindException;
                }

                Bound = true;
            }

            public object Search(SearchRequest request)
            {
                Requests.Add(request);
                if (SearchException is not null)
                {
                    throw SearchException;
                }

                return SearchResult;
            }

            public void Dispose()
            {
                Disposed = true;
            }
        }

        private static Type GetDsPluginType()
        {
            Assembly dsAssembly = Assembly.Load("ds, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            return dsAssembly.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
        }

        private static (IPlugin Plugin, TestMessageManager MessageManager) CreateMockedDsPlugin(
            Func<LdapDirectoryIdentifier, NetworkCredential?, ILdapSession> sessionFactory)
        {
            var mm = new TestMessageManager();
            var plugin = (IPlugin)Activator.CreateInstance(
                GetDsPluginType(),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, sessionFactory },
                culture: null)!;
            return (plugin, mm);
        }

        private static ServerJob MakeJob(object parameters, string taskId = "ds-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "ds",
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private static SearchResultEntryCollection CreateRealSearchResultEntryCollection(
            string distinguishedName,
            Dictionary<string, byte[][]> attributes)
        {
            var attrCollection = (SearchResultAttributeCollection)Activator.CreateInstance(
                typeof(SearchResultAttributeCollection),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: Array.Empty<object>(),
                culture: null)!;

            MethodInfo? addAttr = typeof(SearchResultAttributeCollection).GetMethod(
                "Add",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(addAttr, "Could not locate Add method on SearchResultAttributeCollection.");

            foreach (var (name, rawValues) in attributes)
            {
                var dirAttr = new DirectoryAttribute(name, rawValues.Cast<object>().ToArray());
                addAttr.Invoke(attrCollection, new object[] { name, dirAttr });
            }

            var entry = (SearchResultEntry)Activator.CreateInstance(
                typeof(SearchResultEntry),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { distinguishedName, attrCollection },
                culture: null)!;

            var collection = (SearchResultEntryCollection)Activator.CreateInstance(
                typeof(SearchResultEntryCollection),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: Array.Empty<object>(),
                culture: null)!;

            MethodInfo? addEntry = typeof(SearchResultEntryCollection).GetMethod(
                "Add",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(addEntry, "Could not locate Add method on SearchResultEntryCollection.");
            addEntry.Invoke(collection, new object[] { entry });

            return collection;
        }

        [TestMethod]
        public async Task DsPlugin_InvalidJsonMissingActionUnknownActionAndSet_ReturnErrors()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ds");
            Assert.IsNotNull(plugin, "Failed to load ds plugin.");

            // Invalid JSON
            using var badJson = new ServerJob(new ServerTask { id = "ds-bad", command = "ds", parameters = "{bad" });
            await plugin.Execute(badJson);
            TaskResponse? badJsonResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badJsonResp);
            Assert.AreEqual("error", badJsonResp.status);
            StringAssert.Contains(badJsonResp.user_output, "Failed to parse arguments");

            // Missing action
            using var noAction = MakeJob(new Dictionary<string, string>(), taskId: "ds-noact");
            await plugin.Execute(noAction);
            TaskResponse? noActionResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(noActionResp);
            Assert.AreEqual("error", noActionResp.status);
            Assert.AreEqual("Invalid parameters specified.", noActionResp.user_output);

            // Unknown action
            using var unknown = MakeJob(new Dictionary<string, string> { ["action"] = "bogus" }, taskId: "ds-unk");
            await plugin.Execute(unknown);
            TaskResponse? unknownResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(unknownResp);
            Assert.AreEqual("error", unknownResp.status);
            Assert.AreEqual("No valid command specified", unknownResp.user_output);

            // Unimplemented set action
            using var setJob = MakeJob(new Dictionary<string, string> { ["action"] = "set" }, taskId: "ds-set");
            await plugin.Execute(setJob);
            TaskResponse? setResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(setResp);
            Assert.AreEqual("error", setResp.status);
            Assert.AreEqual("Not implemented yet!", setResp.user_output);
        }

        [TestMethod]
        public async Task DsPlugin_QueryAndDisconnectWithoutConnection_ReturnExpectedMessages()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ds");
            Assert.IsNotNull(plugin, "Failed to load ds plugin.");

            // Query before connect
            using var queryJob = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "query",
                ["objectcategory"] = "user",
            }, taskId: "ds-q0");
            await plugin.Execute(queryJob);
            TaskResponse? queryResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(queryResp);
            Assert.AreEqual("error", queryResp.status);
            StringAssert.Contains(queryResp.user_output, "No active LDAP connection");

            // Disconnect before connect
            using var discJob = MakeJob(new Dictionary<string, string> { ["action"] = "disconnect" }, taskId: "ds-d0");
            await plugin.Execute(discJob);
            TaskResponse? discResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(discResp);
            Assert.IsTrue(discResp.completed);
            Assert.AreEqual("No active LDAP connection.", discResp.user_output);
        }

        [TestMethod]
        public async Task DsPlugin_Connect_ResolvesExplicitDomainEnvFallbackCredentialsAndReconnectDisposal()
        {
            // Arrange
            var created = new List<(LdapDirectoryIdentifier Id, NetworkCredential? Cred, FakeLdapSession Session)>();
            var (plugin, mm) = CreateMockedDsPlugin((id, cred) =>
            {
                var session = new FakeLdapSession();
                created.Add((id, cred, session));
                return session;
            });

            // 1. Explicit domain + server + credentials
            using var conn1 = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "connect",
                ["domain"] = "corp.example.local",
                ["server"] = "dc01.corp.example.local",
                ["username"] = "alice",
                ["password"] = "S3cret!",
            }, taskId: "ds-c1");
            await plugin.Execute(conn1);
            TaskResponse? resp1 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            Assert.IsNotNull(resp1);
            Assert.IsTrue(resp1.completed);
            Assert.AreEqual("Successfully bound to LDAP at corp.example.local", resp1.user_output);
            Assert.AreEqual(1, created.Count);
            CollectionAssert.AreEqual(new[] { "dc01.corp.example.local" }, created[0].Id.Servers);
            Assert.IsNotNull(created[0].Cred);
            Assert.AreEqual("alice", created[0].Cred!.UserName);
            Assert.AreEqual("S3cret!", created[0].Cred!.Password);
            Assert.AreEqual("corp.example.local", created[0].Cred!.Domain);
            Assert.IsTrue(created[0].Session.Bound);

            // 2. Re-connect using env var fallback & default context disposes first session
            string envVar = OperatingSystem.IsWindows() ? "USERDNSDOMAIN" : "DOMAIN";
            string? originalEnv = Environment.GetEnvironmentVariable(envVar);
            try
            {
                Environment.SetEnvironmentVariable(envVar, "env.example.local");
                using var conn2 = MakeJob(new Dictionary<string, string> { ["action"] = "connect" }, taskId: "ds-c2");
                await plugin.Execute(conn2);
                TaskResponse? resp2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                Assert.IsNotNull(resp2);
                Assert.IsTrue(resp2.completed);
                Assert.AreEqual("Successfully bound to LDAP at env.example.local", resp2.user_output);
                Assert.IsTrue(created[0].Session.Disposed, "Previous LDAP session should be disposed on reconnect.");
                Assert.AreEqual(2, created.Count);
                CollectionAssert.AreEqual(new[] { "env.example.local" }, created[1].Id.Servers);
                Assert.IsNull(created[1].Cred);

                // 3. Missing domain when env var is cleared returns error without creating a session
                Environment.SetEnvironmentVariable(envVar, null);
                using var connNoDomain = MakeJob(new Dictionary<string, string> { ["action"] = "connect" }, taskId: "ds-c3");
                await plugin.Execute(connNoDomain);
                TaskResponse? respNoDomain = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                Assert.IsNotNull(respNoDomain);
                Assert.AreEqual("error", respNoDomain.status);
                StringAssert.Contains(respNoDomain.user_output, "Failed to identify domain");
                Assert.AreEqual(2, created.Count);
            }
            finally
            {
                Environment.SetEnvironmentVariable(envVar, originalEnv);
            }

            // 4. Disconnect disposes active session and blocks subsequent queries
            using var disc = MakeJob(new Dictionary<string, string> { ["action"] = "disconnect" }, taskId: "ds-d1");
            await plugin.Execute(disc);
            TaskResponse? discResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(discResp);
            Assert.AreEqual("Connection Disposed", discResp.user_output);
            Assert.IsTrue(created[1].Session.Disposed);

            using var queryAfterDisc = MakeJob(new Dictionary<string, string> { ["action"] = "query" }, taskId: "ds-q-after");
            await plugin.Execute(queryAfterDisc);
            TaskResponse? afterResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(afterResp);
            Assert.AreEqual("error", afterResp.status);
            StringAssert.Contains(afterResp.user_output, "No active LDAP connection");
        }

        [TestMethod]
        public async Task DsPlugin_ConnectBindFailure_DisposesSessionAndLeavesDisconnectedState()
        {
            // Arrange
            FakeLdapSession? failingSession = null;
            var (plugin, mm) = CreateMockedDsPlugin((_, _) =>
            {
                failingSession = new FakeLdapSession { BindException = new LdapException(49, "Invalid credentials") };
                return failingSession;
            });

            // Act
            using var conn = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "connect",
                ["domain"] = "corp.example.local",
                ["username"] = "baduser",
                ["password"] = "wrong",
            }, taskId: "ds-bind-fail");
            await plugin.Execute(conn);
            TaskResponse? bindResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(bindResp);
            Assert.AreEqual("error", bindResp.status);
            StringAssert.Contains(bindResp.user_output, "Invalid credentials");
            Assert.IsNotNull(failingSession);
            Assert.IsTrue(failingSession.Disposed);

            using var query = MakeJob(new Dictionary<string, string> { ["action"] = "query" }, taskId: "ds-q-fail");
            await plugin.Execute(query);
            TaskResponse? queryResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(queryResp);
            Assert.AreEqual("error", queryResp.status);
            StringAssert.Contains(queryResp.user_output, "No active LDAP connection");
        }

        [TestMethod]
        public async Task DsPlugin_Query_ConstructsExpectedBaseDnFiltersAndProperties()
        {
            // Arrange
            var session = new FakeLdapSession();
            var (plugin, mm) = CreateMockedDsPlugin((_, _) => session);

            using var conn = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "connect",
                ["domain"] = "sub.corp.local",
            }, taskId: "ds-c");
            await plugin.Execute(conn);

            // 1. Default base DN, user category + custom filter, trimmed comma properties
            using var q1 = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "query",
                ["objectcategory"] = "USER",
                ["ldapfilter"] = "(adminCount=1)",
                ["properties"] = "cn, sAMAccountName , mail ",
            }, taskId: "ds-q1");
            await plugin.Execute(q1);

            // 2. Explicit searchbase, "all" properties -> no explicit attributes sent, group category includes security groups
            using var q2 = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "query",
                ["objectcategory"] = "group",
                ["searchbase"] = "OU=Admins,DC=sub,DC=corp,DC=local",
                ["properties"] = "all",
            }, taskId: "ds-q2");
            await plugin.Execute(q2);

            // 3. Omitted objectcategory with custom filter does not throw NullReferenceException
            using var q3 = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "query",
                ["ldapfilter"] = "(servicePrincipalName=*)",
            }, taskId: "ds-q3");
            await plugin.Execute(q3);

            // 4. Both objectcategory and ldapfilter omitted -> default (objectCategory=*)
            using var q4 = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "query",
            }, taskId: "ds-q4");
            await plugin.Execute(q4);

            // Assert
            Assert.AreEqual(4, session.Requests.Count);

            SearchRequest r1 = session.Requests[0];
            Assert.AreEqual("DC=sub,DC=corp,DC=local", r1.DistinguishedName);
            Assert.AreEqual("(&(samAccountType=805306368)(adminCount=1))", r1.Filter);
            Assert.AreEqual(SearchScope.Subtree, r1.Scope);
            Assert.AreEqual(TimeSpan.FromSeconds(120), r1.TimeLimit);
            CollectionAssert.AreEqual(new[] { "cn", "sAMAccountName", "mail" }, r1.Attributes.Cast<string>().ToArray());

            SearchRequest r2 = session.Requests[1];
            Assert.AreEqual("OU=Admins,DC=sub,DC=corp,DC=local", r2.DistinguishedName);
            StringAssert.Contains(r2.Filter?.ToString(), "samAccountType=268435456");
            StringAssert.Contains(r2.Filter?.ToString(), "samAccountType=536870912");
            Assert.AreEqual(0, r2.Attributes.Count, "Passing properties='all' should request all attributes (empty attribute list), not a literal 'all' attribute.");

            SearchRequest r3 = session.Requests[2];
            Assert.AreEqual("(servicePrincipalName=*)", r3.Filter);

            SearchRequest r4 = session.Requests[3];
            Assert.AreEqual("(objectCategory=*)", r4.Filter);

            TaskResponse? lastResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(lastResp);
            Assert.IsTrue(lastResp.completed);
            Assert.AreEqual("[]", lastResp.user_output);
        }

        [TestMethod]
        public async Task DsPlugin_Query_RealSearchResultEntryCollectionSerializesToDecodeLdapWireContract()
        {
            // Arrange
            Guid expectedGuid = new("12345678-9abc-def0-1234-56789abcdef0");
            byte[] expectedSidBytes =
            {
                0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x05,
                0x15, 0x00, 0x00, 0x00,
                0x01, 0x02, 0x03, 0x04,
                0x05, 0x06, 0x07, 0x08,
                0xF4, 0x01, 0x00, 0x00, // RID 500
            };

            SearchResultEntryCollection realEntries = CreateRealSearchResultEntryCollection(
                "CN=Administrator,CN=Users,DC=corp,DC=local",
                new Dictionary<string, byte[][]>
                {
                    ["cn"] = new[] { Encoding.UTF8.GetBytes("Administrator") },
                    ["objectGUID"] = new[] { expectedGuid.ToByteArray() },
                    ["objectSid"] = new[] { expectedSidBytes },
                });

            var session = new FakeLdapSession { SearchResult = realEntries };
            var (plugin, mm) = CreateMockedDsPlugin((_, _) => session);

            using var conn = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "connect",
                ["domain"] = "corp.local",
            }, taskId: "ds-wire-c");
            await plugin.Execute(conn);

            // Act
            using var query = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "query",
                ["objectcategory"] = "user",
            }, taskId: "ds-wire-q");
            await plugin.Execute(query);

            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert — matches Python plugin_utilities.decode_ldap schema
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreNotEqual("error", resp.status);

            using JsonDocument doc = JsonDocument.Parse(resp.user_output);
            Assert.AreEqual(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.AreEqual(1, doc.RootElement.GetArrayLength());

            JsonElement item = doc.RootElement[0];
            Assert.AreEqual("CN=Administrator,CN=Users,DC=corp,DC=local", item.GetProperty("DistinguishedName").GetString());

            JsonElement attrs = item.GetProperty("Attributes");
            Assert.AreEqual(JsonValueKind.Object, attrs.ValueKind);

            string? cnB64 = attrs.GetProperty("cn")[0].GetString();
            Assert.AreEqual("Administrator", Encoding.UTF8.GetString(Convert.FromBase64String(cnB64!)));

            string? guidB64 = attrs.GetProperty("objectguid")[0].GetString();
            Assert.AreEqual(expectedGuid, new Guid(Convert.FromBase64String(guidB64!)));

            string? sidB64 = attrs.GetProperty("objectsid")[0].GetString();
            CollectionAssert.AreEqual(expectedSidBytes, Convert.FromBase64String(sidB64!));
        }

        [TestMethod]
        public async Task DsPlugin_QuerySearchFailure_ReturnsErrorResponse()
        {
            // Arrange
            var session = new FakeLdapSession
            {
                SearchException = new LdapException(32, "No such object"),
            };
            var (plugin, mm) = CreateMockedDsPlugin((_, _) => session);

            using var conn = MakeJob(new Dictionary<string, string> { ["action"] = "connect", ["domain"] = "corp.local" }, taskId: "ds-se-c");
            await plugin.Execute(conn);

            // Act
            using var query = MakeJob(new Dictionary<string, string> { ["action"] = "query", ["objectcategory"] = "*" }, taskId: "ds-se-q");
            await plugin.Execute(query);
            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(resp);
            Assert.AreEqual("error", resp.status);
            StringAssert.Contains(resp.user_output, "No such object");
        }

        [TestMethod]
        public async Task DsPlugin_RealConnectToRefusedLoopbackPort_ReturnsErrorAndLeavesDisconnected()
        {
            // Arrange — obtain an unused ephemeral loopback port
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ds");
            Assert.IsNotNull(plugin, "Failed to load ds plugin.");

            // Act
            using var conn = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "connect",
                ["domain"] = "corp.invalid",
                ["server"] = $"127.0.0.1:{unusedPort}",
            }, taskId: "ds-refused");
            await plugin.Execute(conn);
            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreEqual("error", resp.status);

            using var query = MakeJob(new Dictionary<string, string> { ["action"] = "query" }, taskId: "ds-refused-q");
            await plugin.Execute(query);
            TaskResponse? queryResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(queryResp);
            Assert.AreEqual("error", queryResp.status);
            StringAssert.Contains(queryResp.user_output, "No active LDAP connection");
        }

        [TestMethod]
        public async Task AssemblyManager_LoadsDirectoryServicesDependencyAndDsPlugin_AndExecutes()
        {
            // Arrange
            string sdpPath = Path.Combine(AppContext.BaseDirectory, "System.DirectoryServices.Protocols.dll");
            string dsPath = Path.Combine(AppContext.BaseDirectory, "ds.dll");
            Assert.IsTrue(File.Exists(sdpPath), $"Expected dependency at {sdpPath}");
            Assert.IsTrue(File.Exists(dsPath), $"Expected plugin at {dsPath}");

            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            var manager = new AssemblyManager(mm, logger, new TestAgentConfig(), new TestTokenManager(), new TestSpawner(), new PythonManager());

            // Act
            bool depLoaded = manager.LoadAssemblyAsync("load-dep", File.ReadAllBytes(sdpPath));
            bool pluginLoaded = manager.LoadPluginAsync("load-ds", "ds", File.ReadAllBytes(dsPath));

            // Assert
            Assert.IsTrue(depLoaded, "System.DirectoryServices.Protocols.dll should load into plugin context.");
            Assert.IsTrue(pluginLoaded, "ds.dll should load into plugin context.");
            Assert.IsTrue(manager.TryGetPlugin("ds", out IPlugin? dsPlugin));
            Assert.IsNotNull(dsPlugin);
            Assert.AreEqual("ds", dsPlugin.Name);

            using var job = MakeJob(new Dictionary<string, string> { ["action"] = "disconnect" }, taskId: "ds-dyn-1");
            await dsPlugin.Execute(job);
            List<string> responses = mm.GetTaskResponses();
            Assert.IsTrue(responses.Any(r => r.Contains("No active LDAP connection.")));
        }
    }
}
