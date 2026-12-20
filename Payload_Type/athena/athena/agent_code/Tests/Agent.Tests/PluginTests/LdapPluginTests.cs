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
    public sealed class LdapPluginTests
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

        private static Type GetLdapPluginType()
        {
            Assembly ldapAssembly = Assembly.Load("ldap, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            return ldapAssembly.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
        }

        private static (IPlugin Plugin, TestMessageManager MessageManager) CreateMockedLdapPlugin(
            Func<LdapDirectoryIdentifier, NetworkCredential?, ILdapSession> sessionFactory)
        {
            var mm = new TestMessageManager();
            var plugin = (IPlugin)Activator.CreateInstance(
                GetLdapPluginType(),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, sessionFactory },
                culture: null)!;
            return (plugin, mm);
        }

        private static ServerJob MakeJob(object parameters, string taskId = "ldap-1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "ldap",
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

        private static JsonDocument ParseError(TaskResponse? response)
        {
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            return JsonDocument.Parse(response.user_output);
        }

        [TestMethod]
        public async Task LdapPlugin_InvalidJsonMissingActionUnknownActionAndSet_ReturnErrors()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ldap");
            Assert.IsNotNull(plugin, "Failed to load ldap plugin.");

            // Invalid JSON
            using var badJson = new ServerJob(new ServerTask { id = "ldap-bad", command = "ldap", parameters = "{bad" });
            await plugin.Execute(badJson);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "Failed to parse arguments");
            }

            // Missing action
            using var noAction = MakeJob(new Dictionary<string, string>(), taskId: "ldap-noact");
            await plugin.Execute(noAction);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("Invalid parameters specified.", err.RootElement.GetProperty("error").GetString());
            }

            // Unknown action
            using var unknown = MakeJob(new Dictionary<string, string> { ["action"] = "bogus" }, taskId: "ldap-unk");
            await plugin.Execute(unknown);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("No valid command specified", err.RootElement.GetProperty("error").GetString());
            }

            // Unimplemented set action
            using var setJob = MakeJob(new Dictionary<string, string> { ["action"] = "set" }, taskId: "ldap-set");
            await plugin.Execute(setJob);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("Not implemented yet!", err.RootElement.GetProperty("error").GetString());
            }
        }

        [TestMethod]
        public async Task LdapPlugin_QueryAndDisconnectWithoutConnection_ReturnExpectedMessages()
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ldap");
            Assert.IsNotNull(plugin, "Failed to load ldap plugin.");

            // Query before connect
            using var queryJob = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "query",
                ["objectcategory"] = "user",
            }, taskId: "ldap-q0");
            await plugin.Execute(queryJob);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.AreEqual("No active LDAP connection, try running ldap-connect first.", err.RootElement.GetProperty("error").GetString());
            }

            // Disconnect before connect
            using var discJob = MakeJob(new Dictionary<string, string> { ["action"] = "disconnect" }, taskId: "ldap-d0");
            await plugin.Execute(discJob);
            TaskResponse? discResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(discResp);
            Assert.IsTrue(discResp.completed);
            using (JsonDocument doc = JsonDocument.Parse(discResp.user_output))
            {
                Assert.AreEqual("disconnect", doc.RootElement.GetProperty("action").GetString());
                Assert.IsFalse(doc.RootElement.GetProperty("connected").GetBoolean());
                Assert.AreEqual("No active LDAP connection.", doc.RootElement.GetProperty("message").GetString());
            }
        }

        [TestMethod]
        public async Task LdapPlugin_Connect_ResolvesExplicitDomainEnvFallbackCredentialsAndReconnectDisposal()
        {
            // Arrange
            var created = new List<(LdapDirectoryIdentifier Id, NetworkCredential? Cred, FakeLdapSession Session)>();
            var (plugin, mm) = CreateMockedLdapPlugin((id, cred) =>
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
            using (JsonDocument doc1 = JsonDocument.Parse(resp1.user_output))
            {
                Assert.AreEqual("connect", doc1.RootElement.GetProperty("action").GetString());
                Assert.AreEqual("corp.example.local", doc1.RootElement.GetProperty("domain").GetString());
                Assert.IsTrue(doc1.RootElement.GetProperty("connected").GetBoolean());
                Assert.AreEqual("Successfully bound to LDAP at corp.example.local", doc1.RootElement.GetProperty("message").GetString());
            }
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
                using (JsonDocument doc2 = JsonDocument.Parse(resp2.user_output))
                {
                    Assert.AreEqual("connect", doc2.RootElement.GetProperty("action").GetString());
                    Assert.AreEqual("env.example.local", doc2.RootElement.GetProperty("domain").GetString());
                    Assert.IsTrue(doc2.RootElement.GetProperty("connected").GetBoolean());
                }
                Assert.IsTrue(created[0].Session.Disposed, "Previous LDAP session should be disposed on reconnect.");
                Assert.AreEqual(2, created.Count);
                CollectionAssert.AreEqual(new[] { "env.example.local" }, created[1].Id.Servers);
                Assert.IsNull(created[1].Cred);

                // 3. Missing domain when env var is cleared returns error without creating a session
                Environment.SetEnvironmentVariable(envVar, null);
                using var connNoDomain = MakeJob(new Dictionary<string, string> { ["action"] = "connect" }, taskId: "ds-c3");
                await plugin.Execute(connNoDomain);
                using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
                {
                    StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "Failed to identify domain");
                }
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
            using (JsonDocument discDoc = JsonDocument.Parse(discResp.user_output))
            {
                Assert.AreEqual("disconnect", discDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual("env.example.local", discDoc.RootElement.GetProperty("domain").GetString());
                Assert.IsFalse(discDoc.RootElement.GetProperty("connected").GetBoolean());
                Assert.AreEqual("Connection Disposed", discDoc.RootElement.GetProperty("message").GetString());
            }
            Assert.IsTrue(created[1].Session.Disposed);

            using var queryAfterDisc = MakeJob(new Dictionary<string, string> { ["action"] = "query" }, taskId: "ds-q-after");
            await plugin.Execute(queryAfterDisc);
            using (JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "No active LDAP connection");
            }
        }

        [TestMethod]
        public async Task LdapPlugin_ConnectBindFailure_DisposesSessionAndLeavesDisconnectedState()
        {
            // Arrange
            FakeLdapSession? failingSession = null;
            var (plugin, mm) = CreateMockedLdapPlugin((_, _) =>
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

            // Assert
            using (JsonDocument bindErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(bindErr.RootElement.GetProperty("error").GetString(), "Invalid credentials");
            }
            Assert.IsNotNull(failingSession);
            Assert.IsTrue(failingSession.Disposed);

            using var query = MakeJob(new Dictionary<string, string> { ["action"] = "query" }, taskId: "ds-q-fail");
            await plugin.Execute(query);
            using (JsonDocument queryErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(queryErr.RootElement.GetProperty("error").GetString(), "No active LDAP connection");
            }
        }

        [TestMethod]
        public async Task LdapPlugin_Query_ConstructsExpectedBaseDnFiltersAndProperties()
        {
            // Arrange
            var session = new FakeLdapSession();
            var (plugin, mm) = CreateMockedLdapPlugin((_, _) => session);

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
        public async Task LdapPlugin_Query_RealSearchResultEntryCollectionSerializesToDecodeLdapWireContract()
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
            var (plugin, mm) = CreateMockedLdapPlugin((_, _) => session);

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
            Assert.AreEqual("CN=Administrator,CN=Users,DC=corp,DC=local", item.GetProperty("distinguished_name").GetString());

            JsonElement attrs = item.GetProperty("attributes");
            Assert.AreEqual(JsonValueKind.Object, attrs.ValueKind);

            string? cnB64 = attrs.GetProperty("cn")[0].GetString();
            Assert.AreEqual("Administrator", Encoding.UTF8.GetString(Convert.FromBase64String(cnB64!)));

            string? guidB64 = attrs.GetProperty("objectguid")[0].GetString();
            Assert.AreEqual(expectedGuid, new Guid(Convert.FromBase64String(guidB64!)));

            string? sidB64 = attrs.GetProperty("objectsid")[0].GetString();
            CollectionAssert.AreEqual(expectedSidBytes, Convert.FromBase64String(sidB64!));
        }

        [TestMethod]
        public async Task LdapPlugin_QuerySearchFailure_ReturnsErrorResponse()
        {
            // Arrange
            var session = new FakeLdapSession
            {
                SearchException = new LdapException(32, "No such object"),
            };
            var (plugin, mm) = CreateMockedLdapPlugin((_, _) => session);

            using var conn = MakeJob(new Dictionary<string, string> { ["action"] = "connect", ["domain"] = "corp.local" }, taskId: "ds-se-c");
            await plugin.Execute(conn);

            // Act
            using var query = MakeJob(new Dictionary<string, string> { ["action"] = "query", ["objectcategory"] = "*" }, taskId: "ds-se-q");
            await plugin.Execute(query);

            // Assert
            using JsonDocument err = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput()));
            StringAssert.Contains(err.RootElement.GetProperty("error").GetString(), "No such object");
        }

        [TestMethod]
        public async Task LdapPlugin_RealConnectToRefusedLoopbackPort_ReturnsErrorAndLeavesDisconnected()
        {
            // Arrange — obtain an unused ephemeral loopback port
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ldap");
            Assert.IsNotNull(plugin, "Failed to load ldap plugin.");

            // Act
            using var conn = MakeJob(new Dictionary<string, string>
            {
                ["action"] = "connect",
                ["domain"] = "corp.invalid",
                ["server"] = $"127.0.0.1:{unusedPort}",
            }, taskId: "ldap-refused");
            await plugin.Execute(conn);

            // Assert
            using (JsonDocument connErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                Assert.IsFalse(string.IsNullOrEmpty(connErr.RootElement.GetProperty("error").GetString()));
            }

            using var query = MakeJob(new Dictionary<string, string> { ["action"] = "query" }, taskId: "ldap-refused-q");
            await plugin.Execute(query);
            using (JsonDocument queryErr = ParseError(JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())))
            {
                StringAssert.Contains(queryErr.RootElement.GetProperty("error").GetString(), "No active LDAP connection");
            }
        }

        [TestMethod]
        public async Task AssemblyManager_LoadsDirectoryServicesDependencyAndLdapPlugin_AndExecutes()
        {
            // Arrange
            string sdpPath = Path.Combine(AppContext.BaseDirectory, "System.DirectoryServices.Protocols.dll");
            string ldapPath = Path.Combine(AppContext.BaseDirectory, "ldap.dll");
            Assert.IsTrue(File.Exists(sdpPath), $"Expected dependency at {sdpPath}");
            Assert.IsTrue(File.Exists(ldapPath), $"Expected plugin at {ldapPath}");

            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            var manager = new AssemblyManager(mm, logger, new TestAgentConfig(), new TestTokenManager(), new TestSpawner(), new PythonManager());

            // Act
            bool depLoaded = manager.LoadAssemblyAsync("load-dep", File.ReadAllBytes(sdpPath));
            bool pluginLoaded = manager.LoadPluginAsync("load-ldap", "ldap", File.ReadAllBytes(ldapPath));

            // Assert
            Assert.IsTrue(depLoaded, "System.DirectoryServices.Protocols.dll should load into plugin context.");
            Assert.IsTrue(pluginLoaded, "ldap.dll should load into plugin context.");
            Assert.IsTrue(manager.TryGetPlugin("ldap", out IPlugin? ldapPlugin));
            Assert.IsNotNull(ldapPlugin);
            Assert.AreEqual("ldap", ldapPlugin.Name);

            using var job = MakeJob(new Dictionary<string, string> { ["action"] = "disconnect" }, taskId: "ldap-dyn-1");
            await ldapPlugin.Execute(job);
            List<TaskResponse> responses = mm.GetTaskResponses()
                .Select(r => JsonSerializer.Deserialize<TaskResponse>(r)!)
                .ToList();
            TaskResponse discResp = responses.Single(r => r.task_id == "ldap-dyn-1");
            Assert.IsTrue(discResp.completed);
            using JsonDocument discDoc = JsonDocument.Parse(discResp.user_output);
            Assert.AreEqual("disconnect", discDoc.RootElement.GetProperty("action").GetString());
            Assert.IsFalse(discDoc.RootElement.GetProperty("connected").GetBoolean());
            Assert.AreEqual("No active LDAP connection.", discDoc.RootElement.GetProperty("message").GetString());
        }
    }
}
