using System.Diagnostics;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using folder_triage;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class FolderTriagePluginTests
    {
        private const int CertKeyBits = 2048;
        private const string KnownPfxPassword = "password";
        private const string UnknownPfxPassword = "Str0ng!Unknown#Password123";

        private sealed class TempDirectory : IDisposable
        {
            public string FullPath { get; }

            public TempDirectory()
            {
                FullPath = Path.Combine(Path.GetTempPath(), $"athena-folder-triage-test-{Guid.NewGuid():N}");
                Directory.CreateDirectory(FullPath);
            }

            public string Combine(string relativePath) => Path.Combine(FullPath, relativePath);

            public string WriteFile(string relativePath, string contents)
            {
                string fullPath = Combine(relativePath);
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllText(fullPath, contents);
                return fullPath;
            }

            public void Dispose()
            {
                if (!Directory.Exists(FullPath))
                {
                    return;
                }

                foreach (string file in Directory.EnumerateFiles(FullPath, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(FullPath, recursive: true);
            }
        }

        private sealed class StubAccessEvaluator : IAccessEvaluator
        {
            private readonly Func<string, AccessRights>? _onDir;
            private readonly Func<FileInfo, AccessRights>? _onFile;

            public StubAccessEvaluator(
                Func<string, AccessRights>? onDir = null,
                Func<FileInfo, AccessRights>? onFile = null)
            {
                _onDir = onDir;
                _onFile = onFile;
            }

            public AccessRights EvaluateDirectory(string path) =>
                _onDir?.Invoke(path) ?? new AccessRights(true, true, true);

            public AccessRights EvaluateFile(FileInfo fileInfo) =>
                _onFile?.Invoke(fileInfo) ?? new AccessRights(true, true, true);
        }

        private const string DefaultRulesFileId = "default-rules-file-id";
        private static readonly Lazy<string> HostRulesJson = new(LoadHostRulesJson);
        private static readonly Lazy<byte[]> HostRulesBytes = new(() => Encoding.UTF8.GetBytes(HostRulesJson.Value));

        private static string LoadHostRulesJson()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string candidate = Path.Combine(
                    dir.FullName,
                    "Payload_Type", "athena", "athena", "agent_code", "folder-triage", "folder_triage_rules.json");
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }

                dir = dir.Parent;
            }

            throw new FileNotFoundException("Could not locate folder_triage_rules.json.");
        }

        private static RuleCatalog LoadHostCatalog() => RuleCatalog.Parse(HostRulesJson.Value);

        private static IFilePlugin CreateMockedPlugin(
            TestMessageManager mm,
            Func<IAccessEvaluator>? evaluatorFactory = null,
            int chunkSize = 512_000)
        {
            Type pluginType = typeof(RuleCatalog).Assembly
                .GetTypes()
                .Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));

            return (IFilePlugin)Activator.CreateInstance(
                pluginType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, evaluatorFactory ?? (() => new StubAccessEvaluator()), chunkSize },
                culture: null)!;
        }

        private static async Task<int> ExecuteWithFilesAsync(
            IFilePlugin plugin,
            TestMessageManager mm,
            ServerJob job,
            IReadOnlyDictionary<string, byte[]>? files = null)
        {
            int startIndex = mm.taskResponses.Count;
            await plugin.Execute(job);
            int chunkRequests = 0;
            int cursor = startIndex;

            while (cursor < mm.taskResponses.Count)
            {
                string raw = mm.taskResponses[cursor++];
                using JsonDocument doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("upload", out JsonElement upload)
                    || upload.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (doc.RootElement.TryGetProperty("completed", out JsonElement completedEl)
                    && completedEl.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                chunkRequests++;
                string fileId = upload.GetProperty("file_id").GetString()!;
                int chunkNum = upload.GetProperty("chunk_num").GetInt32();
                int chunkSize = upload.GetProperty("chunk_size").GetInt32();
                byte[] data = files is not null && files.TryGetValue(fileId, out byte[]? found)
                    ? found
                    : throw new KeyNotFoundException($"Unexpected file_id '{fileId}' requested.");

                int totalChunks = Math.Max(1, (data.Length + chunkSize - 1) / chunkSize);
                int offset = (chunkNum - 1) * chunkSize;
                int count = Math.Min(chunkSize, Math.Max(0, data.Length - offset));
                string chunkData = count == 0 ? string.Empty : Convert.ToBase64String(data, offset, count);

                await plugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = job.task.id,
                    status = "success",
                    file_id = fileId,
                    total_chunks = totalChunks,
                    chunk_num = chunkNum,
                    chunk_data = chunkData,
                });
            }

            return chunkRequests;
        }

        private static Dictionary<string, byte[]> DefaultRulesFileMap() =>
            new(StringComparer.OrdinalIgnoreCase) { [DefaultRulesFileId] = HostRulesBytes.Value };

        private static ServerJob MakeJob(object parameters, string taskId = "sn-1") =>
            new(new ServerTask
            {
                id = taskId,
                command = "folder-triage",
                parameters = parameters is string raw ? raw : JsonSerializer.Serialize(parameters),
            });

        private static List<TaskResponse> ParseResponses(TestMessageManager mm) =>
            mm.taskResponses
                .Select(raw => JsonSerializer.Deserialize<TaskResponse>(raw)!)
                .ToList();

        private static List<JsonDocument> ParseNdJsonFindings(TestMessageManager mm)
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

        private static void DisposeAll(IEnumerable<JsonDocument> docs)
        {
            foreach (JsonDocument doc in docs)
            {
                doc.Dispose();
            }
        }

        private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
            haystack.IndexOf(needle) >= 0;

        private static X509Certificate2 CreateSelfSignedCert(string subject = "CN=folder-triage-athena.local")
        {
            using var rsa = RSA.Create(CertKeyBits);
            var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        }

        [TestMethod]
        public void RuleCatalog_LoadsHostCatalogAndOmitsRulesFromAssembly()
        {
            // Act
            RuleCatalog catalog = LoadHostCatalog();
            PreparedRuleSet ruleSet = PreparedRuleSet.Build(catalog.CloneRules(), 0);
            byte[] dllBytes = File.ReadAllBytes(typeof(RuleCatalog).Assembly.Location);

            // Assert
            Assert.IsNull(typeof(RuleCatalog).Assembly.GetType("folder_triage.DefaultRules"));
            Assert.IsNotNull(catalog.CertPasswords);
            Assert.AreEqual(33, catalog.CertPasswords.Count);
            Assert.AreEqual(119, ruleSet.AllRules.Count);
            Assert.AreEqual(3, ruleSet.ShareRules.Count);
            Assert.AreEqual(3, ruleSet.DirectoryRules.Count);
            Assert.AreEqual(83, ruleSet.FileRules.Count);
            Assert.AreEqual(28, ruleSet.ContentRules.Count);
            Assert.AreEqual(2, ruleSet.PostMatchRules.Count);
            Assert.IsTrue(ruleSet.AllRules.All(r => r.WordList.Count == r.Regexes.Count));
            Assert.IsTrue(ruleSet.AllRules.All(r => r.Regexes.Count > 0));
            Assert.IsTrue(ruleSet.AllRules.SelectMany(r => r.Regexes).All(rx => rx.MatchTimeout == ClassifierRule.DefaultRegexTimeout));

            var referencedTargets = ruleSet.AllRules
                .Where(r => r.MatchAction == MatchAction.Relay && r.RelayTargets is not null)
                .SelectMany(r => r.RelayTargets!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (ClassifierRule contentRule in ruleSet.ContentRules)
            {
                Assert.IsTrue(referencedTargets.Contains(contentRule.RuleName), $"Orphaned content rule: {contentRule.RuleName}");
            }

            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepWinHashesByName"], "NTDSxDIT", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepDefenderConfigByName"], "SensorConfigurationXjson", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepDomainJoinCredsByName"], "customsettingsXini", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepRemoteAccessConfByName"], "confConsXxml", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepCloudApiKeysByPath"], @"C:\users\a\doctl\configXyaml", 0));

            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepAwsKeysInCode"], "AKIAIOSFODNN7EXAMPLE", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepAwsKeysInCode"], "AKIAIOSFODNN7EXAMPLE,wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepAwsKeysInCode"], "aws_secret_access_key = \"wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY\"", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepAwsKeysInCode"], "aws_secret_access_key = \"12345678901234567890\"", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepAwsKeysInCode"], "aws_secret_access_key = \"${AWS_SECRET_KEY}\"", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepAwsKeysInCode"], "asiaiosfodnn7example", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["KeepAwsKeysInCode"], "var aws_key = null;", 0));
            ClassifierRule slackRule = ruleSet.ByName["KeepSlackTokensInCode"];
            Assert.IsNotNull(RuleMatcher.MatchText(slackRule, "https://hooks.slack.com/services/" + "T" + new string('0', 8) + "/B" + new string('0', 8) + "/" + new string('X', 24), 0));
            Assert.IsNotNull(RuleMatcher.MatchText(slackRule, "xoxe.xoxp-1-" + new string('a', 32), 0));
            Assert.IsNotNull(RuleMatcher.MatchText(slackRule, "xapp-1-A0123456789-1234567890123-" + new string('a', 32), 0));
            Assert.IsNull(RuleMatcher.MatchText(slackRule, "XAPP-1-A0123456789-1234567890123-" + new string('a', 32), 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepS3UriPrefixInCode"], "s3://example-bucket/key", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepCSharpViewstateKeys"], "validationKey=\"ABCDEF12\"", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepInlinePrivateKey"], "-----BEGIN ENCRYPTED PRIVATE KEY-----", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepFFRegexRed"], "\"encryptedPassword\":\"MDoEEPg=\"", 0));

            ClassifierRule passOrKeyRule = ruleSet.ByName["KeepPassOrKeyInCode"];
            string[] passPositives =
            [
                "password = \"Secret123\"",
                "\"password\": \"Secret123!\"",
                "\"apiKey\": \"sk-123456\"",
                "password: Secret123!",
                "DB_PASSWORD=Secret123!",
                "ENV DB_PASSWORD=DockerSecret1!",
                "spring.datasource.password=MyPass123",
                "\"DefaultPassword\"=\"CorpLogin1!\"",
                "<Pass encoding=\"base64\">VGVzdFBhc3M=</Pass>",
                "<S N=\"Password\">PlainClixmlSecret1!</S>",
                "machine host login u password Secret!",
            ];
            foreach (string sample in passPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(passOrKeyRule, sample, 0), $"Expected KeepPassOrKeyInCode match for: {sample}");
            }

            string[] passNegatives =
            [
                "password: string",
                "DB_PASSWORD=${VAR}",
                "\"password\": \"\"",
                "password:\n  secretKeyRef:",
                "cpassword=\"edBSHOwhZLTjt/QS9FeIcJ83mjWA98gw9guKOhJOdcqh+ZGMeXOsQbCpZ3xUjTLfCuNH8pG5aSVYdYw/NglVmQ==\"",
            ];
            foreach (string sample in passNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(passOrKeyRule, sample, 0), $"Unexpected KeepPassOrKeyInCode match for: {sample}");
            }

            ClassifierRule gppRule = ruleSet.ByName["KeepGppPasswords"];
            Assert.AreEqual(Triage.Black, gppRule.Triage);
            Assert.IsNotNull(RuleMatcher.MatchText(gppRule, "cpassword=\"edBSHOwhZLTjt/QS9FeIcJ83mjWA98gw9guKOhJOdcqh+ZGMeXOsQbCpZ3xUjTLfCuNH8pG5aSVYdYw/NglVmQ==\"", 0));
            Assert.IsNull(RuleMatcher.MatchText(gppRule, "cpassword=\"\"", 0));

            ClassifierRule psCredRule = ruleSet.ByName["KeepPsCredentials"];
            Assert.IsNotNull(RuleMatcher.MatchText(psCredRule, "<SS N=\"Password\">01000000d08c9ddf0115d1118c7a00c04fc297eb</SS>", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(psCredRule, "System.Management.Automation.PSCredential", 0));

            ClassifierRule wifiRule = ruleSet.ByName["KeepWifiProfileCreds"];
            Assert.IsNotNull(RuleMatcher.MatchText(wifiRule, "<sharedKey><protected>false</protected><keyMaterial>SyntheticWifiKey123!</keyMaterial></sharedKey>", 0));
            Assert.IsNull(RuleMatcher.MatchText(wifiRule, "<sharedKey><protected>true</protected><keyMaterial>01000000d08c9ddf0115d111</keyMaterial></sharedKey>", 0));

            ClassifierRule uriRule = ruleSet.ByName["KeepUriDbConnStrings"];
            string[] uriPositives =
            [
                "postgresql://app:Secret123!@db.corp.local:5432/prod",
                "mongodb+srv://svc:Secret123!@cluster0.corp.local/admin",
                "redis://:Secret123!@cache.corp.local:6379/0",
            ];
            foreach (string sample in uriPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(uriRule, sample, 0), $"Expected URI conn string match for: {sample}");
            }
            Assert.IsNull(RuleMatcher.MatchText(uriRule, "postgresql://localhost:5432/prod?email=a@b.com", 0));
            Assert.IsNull(RuleMatcher.MatchText(uriRule, "mysql://user:${DB_PASS}@localhost/app", 0));

            ClassifierRule saasRule = ruleSet.ByName["KeepSaasAndAiTokensInCode"];
            string[] saasPositives =
            [
                "sk-proj-" + new string('A', 24),
                "sk-" + new string('a', 20) + "T3BlbkFJ" + new string('b', 20),
                "sk-ant-api03-" + new string('C', 28),
                "sk_live_" + new string('D', 28),
                "rk_live_" + new string('E', 28),
                "SG." + new string('F', 22) + "." + new string('G', 43),
                "hvs." + new string('H', 28),
                "dapi" + string.Concat(Enumerable.Repeat("0123456789abcdef", 2)),
            ];
            foreach (string sample in saasPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(saasRule, sample, 0), $"Expected SaaS/AI token match for: {sample}");
            }
            string[] saasNegatives =
            [
                "sk_test_" + new string('D', 28),
                "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc",
                "0123456789abcdef0123456789abcdef",
                "SG.short.token",
                "DAPI" + string.Concat(Enumerable.Repeat("0123456789abcdef", 2)),
            ];
            foreach (string sample in saasNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(saasRule, sample, 0), $"Unexpected SaaS/AI token match for: {sample}");
            }

            ClassifierRule dollarShareRule = ruleSet.ByName["KeepDollarShares"];
            Assert.AreEqual(Triage.Black, dollarShareRule.Triage);
            Assert.IsNotNull(RuleMatcher.MatchText(dollarShareRule, @"\\SRV01\D$", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(dollarShareRule, @"\\SRV01\Z$", 0));
            Assert.IsNull(RuleMatcher.MatchText(dollarShareRule, @"\\SRV01\Users$", 0));

            ClassifierRule pwFileRule = ruleSet.ByName["KeepPasswordFilesByName"];
            foreach (string name in new[] { "IT_Passwords.xlsx", "Credentials.csv", "LAPS_Export.csv", "AdminCreds.one", "server_pass.one" })
            {
                Assert.IsNotNull(RuleMatcher.MatchText(pwFileRule, name, 0), $"Expected password file match for: {name}");
            }
            foreach (string name in new[] { "Accounts_Payable.xlsx", "compass.xlsx", "credit_report.csv", "elapsed.csv" })
            {
                Assert.IsNull(RuleMatcher.MatchText(pwFileRule, name, 0), $"Unexpected password file match for: {name}");
            }

            Assert.IsNotNull(RuleMatcher.MatchText(
                ruleSet.ByName["KeepDbConnStringPw"],
                "\"ConnectionStrings\": {\n  \"Default\": \"Server=sql;Password=Secret;\"\n}",
                0));

            ClassifierRule csharpConnRule = ruleSet.ByName["KeepCSharpDbConnStringsRed"];
            Assert.IsNotNull(RuleMatcher.MatchText(csharpConnRule, "Server=sql01;User Id=sa;Password=Secret!", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(csharpConnRule, "Host=pg01;Username=app;Password=Secret!", 0));
            string csharpReDoS = string.Concat(Enumerable.Repeat("Data Source=foo;Bar=baz;", 40_000));
            var swCSharp = Stopwatch.StartNew();
            Assert.IsNull(RuleMatcher.MatchText(csharpConnRule, csharpReDoS, 0));
            swCSharp.Stop();
            Assert.IsTrue(swCSharp.ElapsedMilliseconds < 500, $"KeepCSharpDbConnStringsRed took too long: {swCSharp.Elapsed}");

            ClassifierRule phpConnRule = ruleSet.ByName["KeepPhpDbConnStrings"];
            Assert.IsNotNull(RuleMatcher.MatchText(phpConnRule, "mysqli_connect('db', 'root', 'Secret123!')", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(phpConnRule, "new PDO('mysql:host=db;dbname=app', 'u', 'Secret123!')", 0));
            string phpReDoS = "mysql_connect(" + new string('a', 1_000_000);
            var swPhp = Stopwatch.StartNew();
            Assert.IsNull(RuleMatcher.MatchText(phpConnRule, phpReDoS, 0));
            swPhp.Stop();
            Assert.IsTrue(swPhp.ElapsedMilliseconds < 500, $"KeepPhpDbConnStrings took too long: {swPhp.Elapsed}");

            ClassifierRule unattendRule = ruleSet.ByName["KeepUnattendXmlRegexRed"];
            string realisticAutoLogon = "<AutoLogon><Domain>CORP</Domain><Enabled>true</Enabled><Username>"
                + new string('a', 120)
                + "</Username><Password><Value>Secret!</Value></Password></AutoLogon>";
            Assert.IsNotNull(RuleMatcher.MatchText(unattendRule, realisticAutoLogon, 0));
            Assert.IsNotNull(RuleMatcher.MatchText(unattendRule, "<LocalAccount><Password><Value>Secret!</Value></Password></LocalAccount>", 0));
            Assert.IsNull(RuleMatcher.MatchText(unattendRule, "<AutoLogon><Password><Value></Value></Password></AutoLogon>", 0));
            Assert.IsNull(RuleMatcher.MatchText(unattendRule, "<AdministratorPassword><Value>*SENSITIVE*DATA*DELETED*</Value></AdministratorPassword>", 0));

            ClassifierRule azureRule = ruleSet.ByName["KeepAzureSecretsInCode"];
            string[] azurePositives =
            [
                new string('a', 52) + "JQQJ99" + "AZAC" + new string('B', 16) + "AZDO1234",
                new string('A', 76) + "+ASt123456==",
                new string('B', 76) + "+ACDb12345==",
                new string('C', 33) + "+ASb123456=",
                new string('D', 33) + "+ASRs12345=",
                "client_secret = \"8Q~" + new string('a', 37) + "\"",
                "<Secret>7Q~" + new string('b', 31) + "</Secret>",
                "AccountKey=" + new string('Z', 86) + "==",
                "SharedAccessKey=" + new string('Y', 43) + "=",
                "?sv=2022-11-02&ss=b&srt=sco&sp=rl&sig=" + new string('X', 43) + "%3D",
                "?sv=2023-01-03&amp;sr=b&amp;sig=" + new string('W', 43) + "=",
                "?se=2027-01-01&sig=" + new string('V', 43) + "%3D&sp=r&sv=2022-11-02",
                "SharedAccessSignature sr=https%3a%2f%2fns.servicebus.windows.net%2f&sig=" + new string('U', 43) + "%3d&se=1700000000&skn=Root",
            ];
            foreach (string sample in azurePositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(azureRule, sample, 0), $"Expected Azure match for: {sample}");
            }

            string[] azureNegatives =
            [
                "jqqj99" + new string('a', 30),
                "8q~" + new string('a', 37),
                "SharedAccessKeyName=RootManageSharedAccessKey",
                "AccountKey=$(StorageKey)",
                "?sv=2022-11-02&ss=b",
            ];
            foreach (string sample in azureNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(azureRule, sample, 0), $"Unexpected Azure match for: {sample}");
            }

            ClassifierRule devOpsRule = ruleSet.ByName["KeepDevOpsTokensInCode"];
            string[] devOpsPositives =
            [
                "ghp_" + new string('a', 36),
                "ghs_" + new string('b', 36),
                "github_" + "pat_" + new string('A', 22) + "_" + new string('B', 59),
                "glpat-" + new string('c', 20),
                "glpat-" + new string('d', 28) + ".01.12345abcd",
                "oy2" + new string('a', 43),
                "<add key=\"ClearTextPassword\" value=\"FeedSecret123!\" />",
                "npm_" + new string('e', 36),
                ":_authToken=" + new string('E', 40),
                "pypi-" + "AgEIcHlwaS5vcmc" + new string('x', 50),
                "https://contoso.webhook.office.com/webhookb2/11111111-2222-3333-4444-555555555555@66666666-7777-8888-9999-000000000000/IncomingWebhook/abcdef123456/fedcba654321",
                "https://default123.e5.environment.api.powerplatform.com:443/powerautomate/automations/direct/workflows/0123456789abcdef/triggers/manual/paths/invoke?api-version=1&sig=abcdef1234567890ABCDEF",
                "{\"auths\": { \"https://index.docker.io/v1/\": { \"auth\": \"YWxpY2U6U2VjcmV0MTIz\" } }}",
            ];
            foreach (string sample in devOpsPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(devOpsRule, sample, 0), $"Expected DevOps match for: {sample}");
            }

            string[] devOpsNegatives =
            [
                "GHP_" + new string('A', 36),
                "github_" + "pat_organization_read_only_token = var.token",
                "NPM_CONFIG_REGISTRY_LONG_IDENTIFIER_1234567890",
                ":_authToken=${NPM_TOKEN}",
                "<add key=\"ClearTextPassword\" value=\"%NUGET_PAT%\" />",
                "{\"auths\": { \"https://index.docker.io/v1/\": {} }}",
            ];
            foreach (string sample in devOpsNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(devOpsRule, sample, 0), $"Unexpected DevOps match for: {sample}");
            }

            string[] forbiddenMarkers = ["mimikatz", "KeepWinHashesByName", "SolarWinds.R0cks", "CMLoot", "JQQJ99", "KeepAzureSecretsInCode", "KeepDevOpsTokensInCode", "github_pat_", "KeepGppPasswords", "KeepSaasAndAiTokensInCode", "msal_token_cache"];
            foreach (string marker in forbiddenMarkers)
            {
                Assert.IsFalse(ContainsBytes(dllBytes, Encoding.ASCII.GetBytes(marker)), $"ASCII marker leaked: {marker}");
                Assert.IsFalse(ContainsBytes(dllBytes, Encoding.Unicode.GetBytes(marker)), $"UTF-16LE marker leaked: {marker}");
            }
        }

        [TestMethod]
        public void RuleCatalog_ExtendedRulesMatchNewPatterns()
        {
            // Arrange
            RuleCatalog catalog = LoadHostCatalog();
            PreparedRuleSet ruleSet = PreparedRuleSet.Build(catalog.CloneRules(), 0);

            // Cert password list was expanded with common PFX/keystore defaults.
            Assert.IsTrue(catalog.CertPasswords!.Contains("Password1!"));
            Assert.IsTrue(catalog.CertPasswords!.Contains("letmein"));
            Assert.IsTrue(catalog.CertPasswords!.Contains("tomcat"));

            // Generic secret/token key names in assignments, env lines, and YAML.
            ClassifierRule passOrKeyRule = ruleSet.ByName["KeepPassOrKeyInCode"];
            string[] secretKeyPositives =
            [
                "client_secret = \"SuperSecretValue1!\"",
                "app_secret: AppSecretValue123",
                "SECRET_KEY=PySecretValue123",
                "secret_key_base: RailsSecretBase12",
                "access_token=ya29.a0SecretToken1",
                "auth_token = \"TokSecretValue123\"",
                "private_token: GlSecretValue1234",
                "signing_secret = \"SlackSignSecret1!\"",
                "jwt_secret: JwtSecretValue12345",
                "encryption_key = \"EncSecretValue123\"",
                "master_key: MastSecretValue1234",
                "webhook_secret = \"HookSecretValue123\"",
                "ansible_ssh_pass=AnsSshPass12345",
                "ansible_become_pass: AnsBecomePass12",
                "DB_PASS=DbSecretPass12345",
                "<S N=\"AccessToken\">ClixmlToken12345</S>",
                "<S N=\"EncryptionKey\">ClixmlCrypto1234</S>",
            ];
            foreach (string sample in secretKeyPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(passOrKeyRule, sample, 0), $"Expected KeepPassOrKeyInCode match for: {sample}");
            }

            string[] secretKeyNegatives =
            [
                "client_secret: string",
                "client_secret = ${OAUTH_SECRET}",
                "auth_token: null",
                "access_token: <insert-token>",
            ];
            foreach (string sample in secretKeyNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(passOrKeyRule, sample, 0), $"Unexpected KeepPassOrKeyInCode match for: {sample}");
            }

            // URI credentials for http/ftp/smtp/ldap plus Authorization headers.
            ClassifierRule uriRule = ruleSet.ByName["KeepUriDbConnStrings"];
            string[] uriCredPositives =
            [
                "https://ghp_user:GithubPatToken1@github.com/org/repo.git",
                "http://proxyuser:ProxyPass123@proxy.corp.local:8080",
                "sftp://svc:Secret123!@files.corp.local/upload",
                "ftp://ftpuser:Pass1234@files.corp.local/pub",
                "smtps://mailer:MailPass12@smtp.corp.local:587",
                "ldaps://admin:LdapPass123@dc.corp.local",
                "-H \"Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig\"",
                "curl -H 'Authorization: Basic dXNlcjpwYXNzd29yZA==' https://api.corp.local/",
                "{\"Authorization\": \"Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig\"}",
                "'Authorization': 'Basic dXNlcjpwYXNzd29yZA=='",
            ];
            foreach (string sample in uriCredPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(uriRule, sample, 0), $"Expected URI credential match for: {sample}");
            }

            string[] uriCredNegatives =
            [
                "https://github.com/org/repo.git",
                "http://localhost:8080/api",
                "Authorization: Bearer ${TOKEN}",
                "Authorization: Basic <redacted>",
            ];
            foreach (string sample in uriCredNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(uriRule, sample, 0), $"Unexpected URI credential match for: {sample}");
            }

            // JWTs are a separate Yellow triage rule.
            ClassifierRule jwtRule = ruleSet.ByName["KeepJwtTokensInCode"];
            Assert.AreEqual(Triage.Yellow, jwtRule.Triage);
            Assert.IsNotNull(RuleMatcher.MatchText(jwtRule, "token = \"eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c\"", 0));
            Assert.IsNull(RuleMatcher.MatchText(jwtRule, "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc", 0));

            // Modern cloud, DevOps, and SaaS tokens.
            ClassifierRule devOpsRule = ruleSet.ByName["KeepDevOpsTokensInCode"];
            string[] devOpsExtPositives =
            [
                "AIza" + new string('a', 35),
                "GOCSPX-" + new string('a', 24),
                "glrt-" + new string('c', 20),
                "glcbt-" + new string('c', 22),
                "dckr_pat_" + new string('d', 27),
                "dckr_pat_" + new string('d', 30),
                "ATATT3" + new string('e', 50),
                "PMAK-" + new string('f', 30),
                "glsa_" + new string('g', 30),
                "sntrys_" + new string('h', 30),
                "dp.pt." + new string('i', 30),
                "dop_v1_" + string.Concat(Enumerable.Repeat("0123456789abcdef", 3)),
                "rubygems_" + new string('j', 30),
                "cio" + new string('k', 32),
                "$ANSIBLE_VAULT;1.1;AES256",
            ];
            foreach (string sample in devOpsExtPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(devOpsRule, sample, 0), $"Expected DevOps token match for: {sample}");
            }

            string[] devOpsExtNegatives =
            [
                "GLRT-" + new string('C', 20),
                "aiza" + new string('a', 35),
                "gocspx-" + new string('a', 24),
                "ANSIBLE_VAULT;1.1;AES256",
                "dop_v1_" + "0123456789",
                "glrt-" + "short",
            ];
            foreach (string sample in devOpsExtNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(devOpsRule, sample, 0), $"Unexpected DevOps token match for: {sample}");
            }

            ClassifierRule saasRule = ruleSet.ByName["KeepSaasAndAiTokensInCode"];
            string[] saasExtPositives =
            [
                "sk-admin-" + new string('a', 30),
                "sk-ant-admin01-" + new string('b', 30),
                "hf_" + new string('c', 34),
                "gsk_" + new string('d', 40),
                "xai-" + new string('e', 30),
                "pplx-" + new string('f', 30),
                "r8_" + new string('g', 30),
                "hvb." + new string('h', 30),
                "hvr." + new string('i', 30),
                "shpat_" + new string('j', 20),
                "lin_api_" + new string('k', 30),
                "ntn_" + new string('l', 30),
                "1234567890:AA" + new string('m', 33),
                "AGE-SECRET-KEY-1" + string.Concat(Enumerable.Repeat("QPZRY9X8GF2TVDW0S3JN54KHCE6MUA7L", 2)),
                "AGE-SECRET-KEY-1" + string.Concat(Enumerable.Repeat("qpzry9x8gf2tvdw0s3jn54khce6mua7l", 2)),
                "PrivateKey = " + new string('A', 43) + "=",
            ];
            foreach (string sample in saasExtPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(saasRule, sample, 0), $"Expected SaaS/AI token match for: {sample}");
            }

            string[] saasExtNegatives =
            [
                "SK-ADMIN-" + new string('a', 30),
                "sk-ant-admin01-" + new string('b', 10),
                "HF_" + new string('c', 34),
                "age-secret-key-1" + string.Concat(Enumerable.Repeat("qpzry9x8gf2tvdw0s3jn54khce6mua7l", 2)),
                "gsk_" + new string('d', 10),
                "1234567890:BB" + new string('m', 33),
            ];
            foreach (string sample in saasExtNegatives)
            {
                Assert.IsNull(RuleMatcher.MatchText(saasRule, sample, 0), $"Unexpected SaaS/AI token match for: {sample}");
            }

            // CLI, PowerShell, SQL, and Python blind spots.
            ClassifierRule cmdCredRule = ruleSet.ByName["KeepCmdCredentials"];
            string[] cmdPositives =
            [
                "wmic /node:PC01 process call create /password:Pass1234",
                "sc config MyService binPath= \"C:\\svc.exe\" password= Pass1234",
                "sc.exe \\\\srv01 config MyService password= Pass1234",
                "sqlcmd -S db01 -U sa -P StrongPass123",
                "curl -u admin:Passw0rd12 https://api.corp.local/v1",
                "curl --user=admin:Passw0rd12 https://api.corp.local/v1",
                "wget --http-password=Pass1234 https://internal.corp/file.zip",
                "sshpass -p MyPass1234 ssh user@host.corp",
                "plink -pw MyPass1234 user@host.corp",
                "mysql -pRootPass1234 -h db01",
                "mysql --password=RootPass1234 -h db01",
            ];
            foreach (string sample in cmdPositives)
            {
                Assert.IsNotNull(RuleMatcher.MatchText(cmdCredRule, sample, 0), $"Expected KeepCmdCredentials match for: {sample}");
            }

            Assert.IsNull(RuleMatcher.MatchText(cmdCredRule, "mysql -u root -p", 0));
            Assert.IsNull(RuleMatcher.MatchText(cmdCredRule, "mysql -h db01 -P3306 -u root", 0));
            Assert.IsNull(RuleMatcher.MatchText(cmdCredRule, "sqlcmd -S db01 -E -p", 0));
            Assert.IsNull(RuleMatcher.MatchText(cmdCredRule, "sshpass -P passphrase -f key ssh host", 0));
            Assert.IsNull(RuleMatcher.MatchText(cmdCredRule, "curl -A Mozilla/5.0 https://example.com", 0));

            ClassifierRule psCredRule = ruleSet.ByName["KeepPsCredentials"];
            Assert.IsNotNull(RuleMatcher.MatchText(psCredRule, "$cred = New-Object System.Net.NetworkCredential('u', 'p')", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(psCredRule, "New-Object Net.NetworkCredential($user, $pass)", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(psCredRule, "New-Object -TypeName \"System.Net.NetworkCredential\" -ArgumentList $u,$p", 0));

            Assert.IsNotNull(RuleMatcher.MatchText(passOrKeyRule, "<client_secret>SuperSecretValue123</client_secret>", 0));
            Assert.IsNull(RuleMatcher.MatchText(passOrKeyRule, "<client_secret>SuperSecretValue123</other_tag>", 0));

            ClassifierRule sqlRule = ruleSet.ByName["KeepSqlAccountCreation"];
            Assert.IsNotNull(RuleMatcher.MatchText(sqlRule, "ALTER LOGIN sa WITH PASSWORD = 'NewPass1!'", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(sqlRule, "GRANT CONNECT TO appuser IDENTIFIED BY 'Pass1234'", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(sqlRule, "EXEC sp_addlogin 'appuser', 'Pass1234'", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(sqlRule, "EXEC sp_password NULL, 'NewPass1!', 'sa'", 0));

            ClassifierRule pyDbRule = ruleSet.ByName["KeepPyDbConnStrings"];
            Assert.IsNotNull(RuleMatcher.MatchText(pyDbRule, "pymysql.connect(host='db', user='u', password='p')", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(pyDbRule, "engine = create_engine('postgresql://u:p@h/db')", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(pyDbRule, "client = MongoClient('mongodb://u:p@h')", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(pyDbRule, "asyncpg.connect(", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(pyDbRule, "oracledb.connect(", 0));

            // New file, extension, and path rules.
            ClassifierRule browserCredRule = ruleSet.ByName["KeepBrowserCredStoresByName"];
            Assert.IsNotNull(RuleMatcher.MatchText(browserCredRule, "key4.db", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(browserCredRule, "Login Data", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(browserCredRule, "Local State", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(browserCredRule, "cookies.sqlite", 0));
            Assert.IsNull(RuleMatcher.MatchText(browserCredRule, "loginData", 0));
            Assert.IsNull(RuleMatcher.MatchText(browserCredRule, "key4.dbx", 0));

            ClassifierRule cliAuthPathRule = ruleSet.ByName["KeepCliAuthFilesByPath"];
            Assert.IsNotNull(RuleMatcher.MatchText(cliAuthPathRule, @"C:\Users\a\.docker\config.json", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(cliAuthPathRule, "/home/u/.cargo/credentials.toml", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(cliAuthPathRule, @"C:\Users\a\AppData\Roaming\gh\hosts.yml", 0));
            Assert.IsNull(RuleMatcher.MatchText(cliAuthPathRule, "/root/.aws/sso/cache/abc.json", 0));
            Assert.IsNull(RuleMatcher.MatchText(cliAuthPathRule, @"C:\Users\a\.docker\other.json", 0));

            // Cross-platform separators in cloud API key and SSH paths.
            ClassifierRule cloudApiPathRule = ruleSet.ByName["KeepCloudApiKeysByPath"];
            Assert.IsNotNull(RuleMatcher.MatchText(cloudApiPathRule, "/home/u/.aws/credentials", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(cloudApiPathRule, "/root/.aws/sso/cache/abc.json", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(cloudApiPathRule, @"C:\Users\a\.aws\credentials", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(cloudApiPathRule, "/home/u/.kube/config", 0));
            Assert.IsNull(RuleMatcher.MatchText(cloudApiPathRule, "/home/u/.awsx/credentials", 0));

            ClassifierRule sshPathRule = ruleSet.ByName["KeepSSHFilesByPath"];
            Assert.IsNotNull(RuleMatcher.MatchText(sshPathRule, "/home/u/.ssh/id_rsa", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(sshPathRule, @"C:\Users\a\.ssh\id_rsa", 0));
            Assert.IsNull(RuleMatcher.MatchText(sshPathRule, @"C:\Users\a\ssh\id_rsa", 0));

            ClassifierRule mremoteRule = ruleSet.ByName["KeepMremotengBackupByName"];
            Assert.IsNotNull(RuleMatcher.MatchText(mremoteRule, "confCons.xml.2019-06-07_14-13-08.backup", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(mremoteRule, "confCons.xml.2019-06-07_14-13-08", 0));
            Assert.IsNull(RuleMatcher.MatchText(mremoteRule, "confCons.xml.backup", 0));
            Assert.IsNull(RuleMatcher.MatchText(mremoteRule, "confCons.xml", 0));

            ClassifierRule regBackRule = ruleSet.ByName["KeepRegBackByPath"];
            Assert.IsNotNull(RuleMatcher.MatchText(regBackRule, @"C:\Windows\System32\config\RegBack\SOFTWARE", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(regBackRule, @"C:\Windows\System32\config\RegBack\DEFAULT", 0));
            Assert.IsNull(RuleMatcher.MatchText(regBackRule, @"C:\Windows\System32\config\RegBack\SAM", 0));

            ClassifierRule passMgrBundleDirRule = ruleSet.ByName["KeepPassMgrBundlesByDir"];
            Assert.IsNotNull(RuleMatcher.MatchText(passMgrBundleDirRule, "/Users/alice/1Password.opvault", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(passMgrBundleDirRule, @"C:\Users\alice\1Password.agilekeychain", 0));

            ClassifierRule bitlockerRule = ruleSet.ByName["KeepBitlockerKeyByName"];
            Assert.IsNotNull(RuleMatcher.MatchText(bitlockerRule, "BitLocker Recovery Key ABCDEF12-2026-12-28.txt", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(bitlockerRule, "BitLockerRecoveryKey.txt", 0));
            Assert.IsNull(RuleMatcher.MatchText(bitlockerRule, "BitLocker notes.txt", 0));

            ClassifierRule dpapiRule = ruleSet.ByName["KeepDpapiByPath"];
            Assert.IsNotNull(RuleMatcher.MatchText(dpapiRule, @"C:\Users\a\AppData\Roaming\Microsoft\Protect\S-1-5-21\bk", 0));
            Assert.IsNull(RuleMatcher.MatchText(dpapiRule, @"C:\Users\a\AppData\Local\Microsoft\Windows\INetCache\x", 0));

            ClassifierRule cliAuthNameRule = ruleSet.ByName["KeepCliAuthFilesByName"];
            Assert.IsNotNull(RuleMatcher.MatchText(cliAuthNameRule, "credentials.tfrc.json", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(cliAuthNameRule, ".terraformrc", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(cliAuthNameRule, "azureProfile.json", 0));

            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayUnattendXml"], "sysprep.xml", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayConfigByExtension"], ".inf", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepPublishSettingsByExtension"], ".publishsettings", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayVsPublishByName"], "MyProj.pubxml.user", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["RelayVsPublishByName"], "MyProj.pubxml", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayRestClientByExtension"], ".http", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayRestClientByExtension"], ".rest", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayMarkdownByExtension"], ".md", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayNativeByExtension"], ".c", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayNativeByExtension"], ".cpp", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayNativeByExtension"], ".swift", 0));
            Assert.IsNull(RuleMatcher.MatchText(ruleSet.ByName["RelayJsByExtension"], ".cs", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayPerlByExtension"], ".pm", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayShellScriptByExtension"], ".envrc", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayExtensionlessByName"], "fish_history", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepShellHistoryByName"], "fish_history", 0));

            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepKerberosCredentialsByExtension"], ".kirbi", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepPassMgrsByExtension"], ".keyx", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepPassMgrsByExtension"], ".keychain-db", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepDbMgtConfigByName"], "pgpass.conf", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepDbMgtConfigByName"], "cwallet.sso", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepDbMgtConfigByExtension"], ".ncx", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepRemoteAccessConfByExtension"], ".vnc", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepRemoteAccessConfByExtension"], ".pcf", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepVeeamByExtension"], ".vbk", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepMailArchiveByExtension"], ".pst", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepMemDumpByExtension"], ".vmem", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepVMDisksByExtension"], ".qcow2", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepJavaKeystoreByExtension"], ".bks", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepPgpKeyringByExtension"], ".gpg", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["RelayCertByExtension"], ".p8", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepNameContainsGreen"], "delinea_secret.txt", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(ruleSet.ByName["KeepNameContainsGreen"], "BitLocker_Recovery.txt", 0));

            // Noise-reduction additions.
            ClassifierRule discardExtRule = ruleSet.ByName["DiscardByFileExtension"];
            foreach (string ext in new[] { ".woff2", ".mp4", ".scss", ".map", ".mui", ".eot" })
            {
                Assert.IsNotNull(RuleMatcher.MatchText(discardExtRule, ext, 0), $"Expected discard for {ext}");
            }

            ClassifierRule discardDirsRule = ruleSet.ByName["DiscardLargeFalsePosDirs"];
            Assert.IsNotNull(RuleMatcher.MatchText(discardDirsRule, @"C:\proj\.git\objects\pack", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(discardDirsRule, "/home/u/.gradle/caches/modules-2", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(discardDirsRule, @"C:\proj\.venv", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(discardDirsRule, @"C:\ProgramData\Package Cache\pkg", 0));

            ClassifierRule winSysDirsRule = ruleSet.ByName["DiscardWinSystemDirs"];
            Assert.IsNotNull(RuleMatcher.MatchText(winSysDirsRule, @"C:\Users\a\AppData\Local\Google\Chrome\User Data\Default\Cache", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(winSysDirsRule, @"C:\Users\a\AppData\Local\BraveSoftware\Brave-Browser\User Data\Default\Code Cache", 0));
            Assert.IsNotNull(RuleMatcher.MatchText(winSysDirsRule, @"C:\Users\a\AppData\Local\Mozilla\Firefox\Profiles\xyz.Default\cache2", 0));

            // terraform.tfstate.backup is covered by the backup-suffix unwrapping.
            Assert.AreEqual(".tfstate", RuleMatcher.ResolveEffectiveExtension("terraform.tfstate.backup", ".backup"));
        }

        [TestMethod]
        public async Task Execute_InterestFilteringAndRelayDeduplication_WorkCorrectly()
        {
            // Arrange
            PreparedRuleSet blackOnly = PreparedRuleSet.Build(LoadHostCatalog().CloneRules(), 3);
            Assert.IsFalse(blackOnly.ShareRules.Any(r => r.RuleName == "KeepSCCMShares"));
            Assert.IsTrue(blackOnly.ShareRules.Any(r => r.RuleName == "KeepDollarShares"));
            Assert.IsTrue(blackOnly.ShareRules.Any(r => r.RuleName == "DiscardNonFileShares"));

            using var temp = new TempDirectory();
            temp.WriteFile("integrated.config", "Data Source=sql01;Initial Catalog=app;Integrated Security=true;");
            temp.WriteFile("password.config", "Data Source=sql01;User Id=sa;Password=NotARealPassword123;\naws_key = \"AKIAIOSFODNN7EXAMPLE\"");
            temp.WriteFile("infra.tf", "client_secret = \"8Q~" + new string('x', 37) + "\"\n");
            temp.WriteFile("deploy.bicep", "param conn string = 'DefaultEndpointsProtocol=https;AccountName=test;AccountKey=" + new string('Z', 86) + "==;EndpointSuffix=core.windows.net'\n");
            temp.WriteFile("publish.sh", "#!/usr/bin/env bash\nexport GH_TOKEN=\"ghp_" + new string('a', 36) + "\"\n");
            temp.WriteFile("benign.tf", "variable \"region\" {\n  type = string\n  default = \"eastus\"\n}\n");
            temp.WriteFile("benign.bicep", "param location string = resourceGroup().location\n");
            temp.WriteFile("benign.sh", "#!/usr/bin/env bash\necho hello\n");

            temp.WriteFile(".env.production", "DB_PASSWORD=SecretProd123!\n");
            temp.WriteFile(".env.example", "DB_PASSWORD=SecretProd123!\n");
            temp.WriteFile("haproxy.cfg", "password = \"CfgSecret1!\"\n");
            string regPath = temp.Combine("winlogon.reg");
            File.WriteAllText(regPath, "Windows Registry Editor Version 5.00\r\n\"DefaultPassword\"=\"CorpLogin1!\"\r\n", Encoding.Unicode);
            temp.WriteFile("accessKeys.csv", "Access key ID,Secret access key\nAKIAIOSFODNN7EXAMPLE,wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY\n");
            temp.WriteFile("cred.clixml", "<Obj><MS><SS N=\"Password\">01000000d08c9ddf0115d1118c7a00c04fc297eb</SS></MS></Obj>");
            temp.WriteFile("pkg.dtsConfig", "<Configuration Path=\"\\Package.Connections[DB].Properties[Password]\"><ConfiguredValue>SsisPass1!</ConfiguredValue></Configuration>");
            temp.WriteFile("main.bicepparam", "param adminPassword = 'BicepSecret1!'\n");
            temp.WriteFile("app.hcl", "password = \"HclSecret1!\"\n");
            temp.WriteFile("app.jks", "jks");
            temp.WriteFile("trust.keystore", "keystore");
            temp.WriteFile("vault.jceks", "jceks");
            temp.WriteFile("main.go", "const password = \"GoSecret1!\"\n");
            temp.WriteFile("lib.rs", "let password = \"RsSecret1!\";\n");
            temp.WriteFile("App.kt", "val password = \"KtSecret1!\"\n");
            temp.WriteFile("build.gradle", "password = \"GradleSecret1!\"\n");
            temp.WriteFile("Db.vb", "Dim password = \"VbSecret1!\"\n");
            temp.WriteFile("Login.jsx", "const password = \"JsxSecret1!\";\n");
            temp.WriteFile("Form.vue", "const password = \"VueSecret1!\";\n");
            temp.WriteFile("analysis.ipynb", "{\"cells\":[{\"source\":[\"\\\"password\\\": \\\"NbSecret1!\\\"\"]}]}");
            File.WriteAllBytes(temp.Combine("large.sqlite3"), new byte[1_000_005]);
            File.WriteAllBytes(temp.Combine("large.fdb"), new byte[1_000_005]);

            temp.WriteFile(Path.Combine(".kube", "config"), "apiVersion: v1\n");
            temp.WriteFile("kubeconfig", "apiVersion: v1\n");
            temp.WriteFile("Dockerfile", "ENV DB_PASSWORD=DockerSecret1!\n");
            temp.WriteFile("Jenkinsfile", "def password = \"JenkinsSecret1!\"\n");
            temp.WriteFile("Vagrantfile", "password = \"VagrantSecret1!\"\n");
            temp.WriteFile("_netrc", "machine host login u password NetrcSecret!\n");
            temp.WriteFile("zhistory", "export DB_PASSWORD=ZshSecret1!\n");
            temp.WriteFile(Path.Combine("ProgramData", "ssh", "ssh_host_ed25519_key"), "key");
            temp.WriteFile(Path.Combine("ProgramData", "ssh", "ssh_host_ed25519_key.pub"), "pub");
            temp.WriteFile("id_ed25519_sk", "sk");

            temp.WriteFile(Path.Combine("Users", "alice", "AppData", "Roaming", "Microsoft", "Windows", "PowerShell", "PSReadLine", "ConsoleHost_history.txt"), "ConvertTo-SecureString 'Pass123!' -AsPlainText -Force\n");
            temp.WriteFile(Path.Combine("Users", "alice", "AppData", "Local", "Microsoft", "Remote Desktop Connection Manager", "RDCMan.settings"), "<RDCMan/>");
            temp.WriteFile(Path.Combine("Windows", "System32", "inetsrv", "config", "applicationHost.config"), "<processModel password=\"IisSecret1!\" />");
            temp.WriteFile(Path.Combine("Windows", "System32", "Sysprep", "unattend.xml"), "<AutoLogon><Domain>CORP</Domain><Enabled>true</Enabled><Username>admin</Username><Password><Value>UnattendPass1!</Value></Password></AutoLogon>");
            temp.WriteFile(Path.Combine("Finance", "Servicing", "secrets.json"), "{\"password\": \"FinanceSecret1!\"}");
            temp.WriteFile(Path.Combine("Sales", "Locale", "creds.ini"), "password=SalesSecret1!\n");
            temp.WriteFile(Path.Combine("Windows", "System32", "DriverStore", "driver.ini"), "password=ShouldNotMatch1!\n");
            temp.WriteFile(Path.Combine("Windows", "servicing", "update.xml"), "<Password>ShouldNotMatch1!</Password>");

            temp.WriteFile(Path.Combine("Policies", "Groups", "Groups.xml"), "<Groups><User><Properties cpassword=\"edBSHOwhZLTjt/QS9FeIcJ83mjWA98gw9guKOhJOdcqh+ZGMeXOsQbCpZ3xUjTLfCuNH8pG5aSVYdYw/NglVmQ==\"/></User></Groups>");
            temp.WriteFile(Path.Combine("Users", "alice", ".azure", "msal_token_cache.bin"), "cache");
            temp.WriteFile(Path.Combine("Users", "alice", ".azure", "commandIndex.json"), "{}");
            temp.WriteFile(Path.Combine("Users", "alice", "AppData", "Local", "Microsoft", "Azure PowerShell", "TokenCache.dat"), "cache");
            temp.WriteFile(Path.Combine("Users", "alice", "AppData", "Roaming", "gcloud", "credentials.db"), "db");
            temp.WriteFile(Path.Combine("Users", "alice", ".vault-token"), "tok");
            temp.WriteFile("IT_Passwords.xlsx", "xlsx");
            temp.WriteFile("Credentials.csv", "csv");
            temp.WriteFile("LAPS_Export.csv", "csv");
            temp.WriteFile(Path.Combine("Notes", "Ops_Creds.one"), "one");
            temp.WriteFile("sitemanager.xml", "<FileZilla3/>");
            temp.WriteFile("WinSCP.ini", "[Sessions]");
            temp.WriteFile(Path.Combine("Deploy", "Control", "Bootstrap.ini"), "[Settings]");
            temp.WriteFile("data-sources.json", "{}");
            temp.WriteFile("wifi.xml", "<WLANProfile><sharedKey><protected>false</protected><keyMaterial>SyntheticWifi123!</keyMaterial></sharedKey></WLANProfile>");
            temp.WriteFile(Path.Combine(".docker", "config.json"), "{\"auths\": { \"https://index.docker.io/v1/\": { \"auth\": \"YWxpY2U6U2VjcmV0MTIz\" } }}");
            File.WriteAllBytes(temp.Combine("prod.tfstate"), new byte[1_000_005]);
            File.WriteAllBytes(temp.Combine("terraform.tfstate.backup"), new byte[1_000_005]);
            File.WriteAllBytes(temp.Combine("PowerShell_transcript.SRV01.abc.20260415.txt"), new byte[1_000_005]);
            temp.WriteFile("PowerShell_transcript.SRV02.def.20260415.log", "ConvertTo-SecureString 'Pass123!' -AsPlainText -Force\n");
            temp.WriteFile("legacy.mdb", "mdb");
            temp.WriteFile("app.accdb", "accdb");
            temp.WriteFile("export.bacpac", "bacpac");

            var mm = new TestMessageManager();
            IFilePlugin plugin = CreateMockedPlugin(mm);
            using var job = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["interest"] = 2,
                ["default_rules_file"] = DefaultRulesFileId,
            });

            var mmBlack = new TestMessageManager();
            IFilePlugin pluginBlack = CreateMockedPlugin(mmBlack);
            using var blackJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["interest"] = 3,
                ["default_rules_file"] = DefaultRulesFileId,
            }, taskId: "sn-black");

            var mmYellow = new TestMessageManager();
            IFilePlugin pluginYellow = CreateMockedPlugin(mmYellow);
            using var yellowJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["interest"] = 1,
                ["default_rules_file"] = DefaultRulesFileId,
            }, taskId: "sn-yellow");

            // Act
            Dictionary<string, byte[]> files = DefaultRulesFileMap();
            await ExecuteWithFilesAsync(plugin, mm, job, files);
            await ExecuteWithFilesAsync(pluginBlack, mmBlack, blackJob, files);
            await ExecuteWithFilesAsync(pluginYellow, mmYellow, yellowJob, files);

            // Assert
            List<JsonDocument> records = ParseNdJsonFindings(mm);
            List<JsonDocument> blackRecords = ParseNdJsonFindings(mmBlack);
            List<JsonDocument> yellowRecords = ParseNdJsonFindings(mmYellow);
            try
            {
                Assert.IsFalse(records.Any(d => d.RootElement.GetProperty("rule").GetString() == "KeepCSharpDbConnStringsYellow"));
                int redMatches = records.Count(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepCSharpDbConnStringsRed"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("password.config", StringComparison.OrdinalIgnoreCase));
                Assert.AreEqual(1, redMatches, "Expected deduplicated RelayCSharpByExtension to emit KeepCSharpDbConnStringsRed exactly once.");
                int awsMatches = records.Count(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepAwsKeysInCode"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("password.config", StringComparison.OrdinalIgnoreCase));
                Assert.AreEqual(1, awsMatches, "Expected overlapping RelayCSharpByExtension and RelayConfigByExtension to emit KeepAwsKeysInCode exactly once.");
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepAzureSecretsInCode"
                    && d.RootElement.GetProperty("triage").GetString() == "Red"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("infra.tf", StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepAzureSecretsInCode"
                    && d.RootElement.GetProperty("triage").GetString() == "Red"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("deploy.bicep", StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepDevOpsTokensInCode"
                    && d.RootElement.GetProperty("triage").GetString() == "Red"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("publish.sh", StringComparison.OrdinalIgnoreCase)));

                string[] expectedMatchedSuffixes =
                [
                    ".env.production", "haproxy.cfg", "winlogon.reg", "accessKeys.csv", "cred.clixml",
                    "pkg.dtsConfig", "main.bicepparam", "app.hcl", "app.jks", "trust.keystore", "vault.jceks",
                    "main.go", "lib.rs", "App.kt", "build.gradle", "Db.vb", "Login.jsx", "Form.vue", "analysis.ipynb",
                    Path.Combine(".kube", "config"), "kubeconfig", "Dockerfile", "Jenkinsfile", "Vagrantfile",
                    "_netrc", "zhistory", "ssh_host_ed25519_key", "id_ed25519_sk",
                    "ConsoleHost_history.txt", "RDCMan.settings", "applicationHost.config", "unattend.xml",
                    Path.Combine("Finance", "Servicing", "secrets.json"),
                    Path.Combine("Sales", "Locale", "creds.ini"),
                    "IT_Passwords.xlsx", "Credentials.csv", "LAPS_Export.csv", Path.Combine("Notes", "Ops_Creds.one"),
                    "sitemanager.xml", "WinSCP.ini", Path.Combine("Deploy", "Control", "Bootstrap.ini"),
                    "data-sources.json", "wifi.xml", Path.Combine(".docker", "config.json"),
                    "prod.tfstate", "terraform.tfstate.backup", "PowerShell_transcript.SRV02.def.20260415.log",
                ];
                foreach (string suffix in expectedMatchedSuffixes)
                {
                    Assert.IsTrue(
                        records.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)),
                        $"Expected finding for {suffix}.");
                }

                int gppMatches = records.Count(d => d.RootElement.GetProperty("path").GetString()!.EndsWith("Groups.xml", StringComparison.OrdinalIgnoreCase));
                Assert.AreEqual(1, gppMatches, "Expected Groups.xml to emit only KeepGppPasswords without duplicate KeepPassOrKeyInCode.");
                Assert.IsTrue(blackRecords.Any(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepGppPasswords"
                    && d.RootElement.GetProperty("triage").GetString() == "Black"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("Groups.xml", StringComparison.OrdinalIgnoreCase)));
                foreach (string blackSuffix in new[]
                {
                    "msal_token_cache.bin",
                    Path.Combine("Azure PowerShell", "TokenCache.dat"),
                    Path.Combine("gcloud", "credentials.db"),
                    ".vault-token",
                })
                {
                    Assert.IsTrue(
                        blackRecords.Any(d =>
                            d.RootElement.GetProperty("triage").GetString() == "Black"
                            && d.RootElement.GetProperty("path").GetString()!.EndsWith(blackSuffix, StringComparison.OrdinalIgnoreCase)),
                        $"Expected Black finding for {blackSuffix}.");
                }

                string[] expectedIgnoredSuffixes =
                [
                    "benign.tf", "benign.bicep", "benign.sh", ".env.example",
                    "ssh_host_ed25519_key.pub", "driver.ini", "update.xml", "commandIndex.json",
                ];
                foreach (string ignored in expectedIgnoredSuffixes)
                {
                    Assert.IsFalse(
                        records.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith(ignored, StringComparison.OrdinalIgnoreCase)),
                        $"Expected no findings for {ignored}.");
                }

                Assert.IsTrue(yellowRecords.Any(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepDatabaseByExtension"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("large.sqlite3", StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(yellowRecords.Any(d =>
                    d.RootElement.GetProperty("rule").GetString() == "KeepDatabaseByExtension"
                    && d.RootElement.GetProperty("path").GetString()!.EndsWith("large.fdb", StringComparison.OrdinalIgnoreCase)));
                foreach (string yellowSuffix in new[] { "PowerShell_transcript.SRV01.abc.20260415.txt", "legacy.mdb", "app.accdb", "export.bacpac" })
                {
                    Assert.IsTrue(
                        yellowRecords.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith(yellowSuffix, StringComparison.OrdinalIgnoreCase)),
                        $"Expected Yellow+ finding for {yellowSuffix}.");
                }
                Assert.IsFalse(records.Any(d => d.RootElement.GetProperty("kind").GetString() is "Share" or "Directory"), "Green/Yellow root should be filtered at interest=2.");
            }
            finally
            {
                DisposeAll(records);
                DisposeAll(blackRecords);
                DisposeAll(yellowRecords);
            }
        }

        [TestMethod]
        public async Task Execute_RootsOnlyAndDenied_RespectFlagsAndDiscardRules()
        {
            // Arrange
            Assert.IsTrue(FolderTriageRequestParser.TryParse("{\"targets\":[\"C:\"]}", out FolderTriageOptions? driveOpts, out _, out _));
            Assert.AreEqual(@"C:\", driveOpts!.Targets[0]);

            using var temp = new TempDirectory();
            temp.WriteFile("id_rsa", "ignored-in-roots-only");
            string missing = temp.Combine("missing-folder");

            var mmDenied = new TestMessageManager();
            IFilePlugin pluginDenied = CreateMockedPlugin(mmDenied);
            using var deniedJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { @"\\server\IPC$", @"\\server\PRINT$", @"\\server\DeniedShare$", temp.FullPath, missing },
                ["roots_only"] = true,
                ["denied"] = true,
                ["default_rules_file"] = DefaultRulesFileId,
            });

            var mmNoDenied = new TestMessageManager();
            IFilePlugin pluginNoDenied = CreateMockedPlugin(mmNoDenied);
            using var noDeniedJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { missing },
                ["roots_only"] = true,
                ["denied"] = false,
                ["default_rules_file"] = DefaultRulesFileId,
            });

            // Act
            Dictionary<string, byte[]> files = DefaultRulesFileMap();
            await ExecuteWithFilesAsync(pluginDenied, mmDenied, deniedJob, files);
            await ExecuteWithFilesAsync(pluginNoDenied, mmNoDenied, noDeniedJob, files);

            // Assert
            List<JsonDocument> records = ParseNdJsonFindings(mmDenied);
            List<JsonDocument> noDeniedRecords = ParseNdJsonFindings(mmNoDenied);
            try
            {
                Assert.IsFalse(records.Any(d => d.RootElement.GetProperty("path").GetString()!.Contains("IPC$", StringComparison.OrdinalIgnoreCase)));
                Assert.IsFalse(records.Any(d => d.RootElement.GetProperty("path").GetString()!.Contains("PRINT$", StringComparison.OrdinalIgnoreCase)));
                Assert.IsFalse(records.Any(d => d.RootElement.GetProperty("kind").GetString() == "File"));
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("kind").GetString() == "Directory"
                    && d.RootElement.GetProperty("rule").GetString() == "FolderAccess"
                    && d.RootElement.GetProperty("path").GetString() == temp.FullPath
                    && d.RootElement.GetProperty("access").GetString() == "RWM"));
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("kind").GetString() == "Directory"
                    && d.RootElement.GetProperty("path").GetString() == missing
                    && d.RootElement.GetProperty("triage").GetString() == "Gray"
                    && d.RootElement.GetProperty("rule").GetString() == "Denied"));
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("kind").GetString() == "Share"
                    && d.RootElement.GetProperty("path").GetString() == @"\\server\DeniedShare$"
                    && d.RootElement.GetProperty("triage").GetString() == "Gray"
                    && d.RootElement.GetProperty("rule").GetString() == "Denied"));
                Assert.AreEqual(0, noDeniedRecords.Count);
            }
            finally
            {
                DisposeAll(records);
                DisposeAll(noDeniedRecords);
            }
        }

        [TestMethod]
        public async Task Execute_MatchesBackupSharedReadPrunesSystemDirAndPostMatchDiscards()
        {
            // Arrange
            using var temp = new TempDirectory();
            temp.WriteFile("vault.kdbx.bak", "backup");
            temp.WriteFile(Path.Combine("bait", "winsxs", "id_rsa"), "should-be-pruned");
            string sharedConfig = temp.WriteFile("app.config", "aws_key = \"EXAMPLE\"");
            temp.WriteFile("psexec.exe", "password='value'");

            using var writerHandle = new FileStream(sharedConfig, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            string customRulesJson = """
                [
                  {"EnumerationScope":"FileEnumeration","RuleName":"KeepPsexecTest","MatchAction":"Snaffle","MatchLocation":"FileName","WordListType":"Exact","WordList":["psexec\\.exe"],"Triage":"Red"},
                  {"EnumerationScope":"FileEnumeration","RuleName":"KeepBackupKdbx","MatchAction":"Snaffle","MatchLocation":"FileExtension","WordListType":"Exact","WordList":["\\.kdbx"],"Triage":"Black"},
                  {"EnumerationScope":"FileEnumeration","RuleName":"RelayConfig","MatchAction":"Relay","RelayTargets":["KeepAws"],"MatchLocation":"FileExtension","WordListType":"Exact","WordList":["\\.config"],"Triage":"Green"},
                  {"EnumerationScope":"ContentsEnumeration","RuleName":"KeepAws","MatchAction":"Snaffle","MatchLocation":"FileContentAsString","WordListType":"Regex","WordList":["aws_key"],"Triage":"Red"},
                  {"EnumerationScope":"DirectoryEnumeration","RuleName":"DiscardWinsxs","MatchAction":"Discard","MatchLocation":"FilePath","WordListType":"Contains","WordList":["winsxs"],"Triage":"Green"},
                  {"EnumerationScope":"PostMatch","RuleName":"DiscardPsexec","MatchAction":"Discard","MatchLocation":"FileName","WordListType":"Exact","WordList":["psexec\\.exe"],"Triage":"Green"}
                ]
                """;
            var mm = new TestMessageManager();
            IFilePlugin plugin = CreateMockedPlugin(mm);
            using var job = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["rules_file"] = "custom-rules-id",
                ["threads"] = 2,
            });

            using var backupTemp = new TempDirectory();
            backupTemp.WriteFile("ProdDB.2026.04.15.bak", "db");
            backupTemp.WriteFile("SQL01.Master.bak", "db");
            backupTemp.WriteFile("unattend.xml.bak", "<AutoLogon><Domain>CORP</Domain><Enabled>true</Enabled><Username>admin</Username><Password><Value>BakSecret1!</Value></Password></AutoLogon>");
            backupTemp.WriteFile("id_rsa.bak", "ssh-key");
            backupTemp.WriteFile("ConsoleHost_history.txt.bak", "ConvertTo-SecureString 'BakPass!' -AsPlainText -Force");
            backupTemp.WriteFile("logins.json.bak", "{\"encryptedPassword\":\"MDoEEPg=\"}");
            backupTemp.WriteFile("vault.kdbx.old", "kdbx");
            backupTemp.WriteFile("id_rsa.orig", "ssh-key");
            backupTemp.WriteFile("wp-config.php~", "<?php mysqli_connect('db', 'u', 'Secret1!');");
            backupTemp.WriteFile("unattend.xml.save", "<AutoLogon><Domain>CORP</Domain><Enabled>true</Enabled><Username>admin</Username><Password><Value>SaveSecret1!</Value></Password></AutoLogon>");
            backupTemp.WriteFile("app.config.backup", "Server=s;Password=p;");
            backupTemp.WriteFile("keys.txt.bkp", "AKIAIOSFODNN7EXAMPLE");

            var mmDefault = new TestMessageManager();
            IFilePlugin defaultPlugin = CreateMockedPlugin(mmDefault);
            using var defaultJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { backupTemp.FullPath },
                ["interest"] = 1,
                ["threads"] = 2,
                ["default_rules_file"] = DefaultRulesFileId,
            }, taskId: "sn-bak-default");

            // Act
            await ExecuteWithFilesAsync(plugin, mm, job, new Dictionary<string, byte[]>
            {
                ["custom-rules-id"] = Encoding.UTF8.GetBytes(customRulesJson),
            });
            await ExecuteWithFilesAsync(defaultPlugin, mmDefault, defaultJob, DefaultRulesFileMap());

            // Assert
            List<JsonDocument> records = ParseNdJsonFindings(mm);
            List<JsonDocument> defaultRecords = ParseNdJsonFindings(mmDefault);
            try
            {
                Assert.IsTrue(records.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith("vault.kdbx.bak", StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("path").GetString()!.EndsWith("app.config", StringComparison.OrdinalIgnoreCase)
                    && d.RootElement.GetProperty("rule").GetString() == "KeepAws"));
                Assert.IsFalse(records.Any(d => d.RootElement.GetProperty("path").GetString()!.Contains("winsxs", StringComparison.OrdinalIgnoreCase)));
                Assert.IsFalse(records.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith("psexec.exe", StringComparison.OrdinalIgnoreCase)));

                string[] expectedBakDb = ["ProdDB.2026.04.15.bak", "SQL01.Master.bak"];
                foreach (string name in expectedBakDb)
                {
                    Assert.IsTrue(defaultRecords.Any(d =>
                        d.RootElement.GetProperty("rule").GetString() == "KeepDatabaseByExtension"
                        && d.RootElement.GetProperty("path").GetString()!.EndsWith(name, StringComparison.OrdinalIgnoreCase)),
                        $"Expected KeepDatabaseByExtension for {name}.");
                }

                string[] expectedUnwrapped =
                [
                    "unattend.xml.bak", "id_rsa.bak", "ConsoleHost_history.txt.bak", "logins.json.bak",
                    "vault.kdbx.old", "id_rsa.orig", "wp-config.php~", "unattend.xml.save",
                    "app.config.backup", "keys.txt.bkp",
                ];
                foreach (string name in expectedUnwrapped)
                {
                    Assert.IsTrue(defaultRecords.Any(d =>
                        d.RootElement.GetProperty("path").GetString()!.EndsWith(name, StringComparison.OrdinalIgnoreCase)),
                        $"Expected backup-unwrapped finding for {name}.");
                }
            }
            finally
            {
                DisposeAll(records);
                DisposeAll(defaultRecords);
            }
        }

        [TestMethod]
        public async Task Execute_SccmContentLib_ResolvesIniToFileLibWithAlternativePath()
        {
            // Arrange
            using var temp = new TempDirectory();
            const string Hash = "ABCDEF0123456789";
            temp.WriteFile(Path.Combine("SCCMContentLib", "FileLib", Hash[..4], Hash), "data");
            temp.WriteFile(Path.Combine("SCCMContentLib", "DataLib", "secret.kdbx.INI"), $"[File]\nHash={Hash}\n");

            Assert.IsTrue(FolderScanner.GetLeafSegment(@"\\sccm01\SCCMContentLib$").SequenceEqual("SCCMContentLib$"));

            var mm = new TestMessageManager();
            IFilePlugin plugin = CreateMockedPlugin(mm);
            using var job = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["threads"] = 2,
                ["default_rules_file"] = DefaultRulesFileId,
            });

            var mmRoot = new TestMessageManager();
            IFilePlugin pluginRoot = CreateMockedPlugin(mmRoot);
            using var rootJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.Combine("SCCMContentLib") },
                ["threads"] = 2,
                ["default_rules_file"] = DefaultRulesFileId,
            }, taskId: "sn-sccm-root");

            // Act
            Dictionary<string, byte[]> files = DefaultRulesFileMap();
            await ExecuteWithFilesAsync(plugin, mm, job, files);
            await ExecuteWithFilesAsync(pluginRoot, mmRoot, rootJob, files);

            // Assert
            List<JsonDocument> records = ParseNdJsonFindings(mm);
            List<JsonDocument> rootRecords = ParseNdJsonFindings(mmRoot);
            try
            {
                Assert.IsTrue(records.Any(d =>
                    d.RootElement.GetProperty("kind").GetString() == "File"
                    && d.RootElement.TryGetProperty("alternative_path", out JsonElement alt)
                    && (alt.GetString() ?? string.Empty).EndsWith("secret.kdbx", StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(rootRecords.Any(d =>
                    d.RootElement.GetProperty("kind").GetString() == "File"
                    && d.RootElement.TryGetProperty("alternative_path", out JsonElement alt)
                    && (alt.GetString() ?? string.Empty).EndsWith("secret.kdbx", StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                DisposeAll(records);
                DisposeAll(rootRecords);
            }
        }

        [TestMethod]
        public void CertInspector_InspectsPemDerAndPfxFiles()
        {
            // Arrange
            using var temp = new TempDirectory();
            using X509Certificate2 cert = CreateSelfSignedCert();
            using X509Certificate2 caCert = CreateSelfSignedCert("CN=folder-triage-ca.local");
            using X509Certificate2 leafCert = CreateSelfSignedCert("CN=folder-triage-leaf.local");
            string keyPem = cert.GetRSAPrivateKey()!.ExportRSAPrivateKeyPem();
            string leafKeyPem = leafCert.GetRSAPrivateKey()!.ExportRSAPrivateKeyPem();
            var pbe = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000);
            string encryptedLeafKeyPem = leafCert.GetRSAPrivateKey()!.ExportEncryptedPkcs8PrivateKeyPem(KnownPfxPassword, pbe);
            string pemPath = temp.WriteFile("key.pem", cert.ExportCertificatePem() + "\n" + keyPem);
            string pemBakPath = temp.WriteFile("key.pem.bak", cert.ExportCertificatePem() + "\n" + keyPem);
            string sccmPemPath = temp.WriteFile("ABCDEF012345", cert.ExportCertificatePem() + "\n" + keyPem);
            string standaloneKeyPath = temp.WriteFile("onlykey.pem", keyPem);
            string standaloneDotKeyPath = temp.WriteFile("wildcard.corp.key", leafKeyPem);
            string standaloneEncKeyPath = temp.WriteFile("encrypted.key", encryptedLeafKeyPem);
            string caFirstBundlePath = temp.WriteFile("bundle.crt", caCert.ExportCertificatePem() + "\n" + leafCert.ExportCertificatePem() + "\n" + leafKeyPem);
            string caFirstEncBundlePath = temp.WriteFile("bundle-enc.pem", caCert.ExportCertificatePem() + "\n" + leafCert.ExportCertificatePem() + "\n" + encryptedLeafKeyPem);
            string pemCerPath = temp.WriteFile("server.cer", cert.ExportCertificatePem() + "\n" + keyPem);
            string derPath = temp.Combine("pub.der");
            string corruptDerPath = temp.WriteFile("corrupt.der", "not-a-cert");
            string knownPath = temp.Combine("known.pfx");
            string knownOldPath = temp.Combine("known.pfx.old");
            string lockedPath = temp.Combine("locked.pfx");
            string derP8Path = temp.Combine("plain.p8");
            string encDerP8KnownPath = temp.Combine("known.p8");
            string encDerP8LockedPath = temp.Combine("locked.p8");
            File.WriteAllBytes(derPath, cert.Export(X509ContentType.Cert));
            File.WriteAllBytes(knownPath, cert.Export(X509ContentType.Pfx, KnownPfxPassword));
            File.WriteAllBytes(knownOldPath, cert.Export(X509ContentType.Pfx, KnownPfxPassword));
            File.WriteAllBytes(lockedPath, cert.Export(X509ContentType.Pfx, UnknownPfxPassword));
            File.WriteAllBytes(derP8Path, leafCert.GetRSAPrivateKey()!.ExportPkcs8PrivateKey());
            File.WriteAllBytes(encDerP8KnownPath, leafCert.GetRSAPrivateKey()!.ExportEncryptedPkcs8PrivateKey(KnownPfxPassword, pbe));
            File.WriteAllBytes(encDerP8LockedPath, leafCert.GetRSAPrivateKey()!.ExportEncryptedPkcs8PrivateKey(UnknownPfxPassword, pbe));
            var inspector = new CertInspector(LoadHostCatalog().CertPasswords);
            var emptyPwInspector = new CertInspector();
            CollectionAssert.Contains(emptyPwInspector.Inspect(new FileInfo(knownPath)).ToList(), "HasPassword");

            // Act
            IReadOnlyList<string> pemReasons = inspector.Inspect(new FileInfo(pemPath));
            IReadOnlyList<string> pemBakReasons = inspector.Inspect(new FileInfo(pemBakPath));
            IReadOnlyList<string> sccmPemReasons = inspector.Inspect(new FileInfo(sccmPemPath), "sccm_key.pem");
            IReadOnlyList<string> standaloneKeyReasons = inspector.Inspect(new FileInfo(standaloneKeyPath));
            IReadOnlyList<string> standaloneDotKeyReasons = inspector.Inspect(new FileInfo(standaloneDotKeyPath));
            IReadOnlyList<string> standaloneEncKeyReasons = inspector.Inspect(new FileInfo(standaloneEncKeyPath));
            IReadOnlyList<string> caFirstReasons = inspector.Inspect(new FileInfo(caFirstBundlePath));
            IReadOnlyList<string> caFirstEncReasons = inspector.Inspect(new FileInfo(caFirstEncBundlePath));
            IReadOnlyList<string> pemCerReasons = inspector.Inspect(new FileInfo(pemCerPath));
            IReadOnlyList<string> derReasons = inspector.Inspect(new FileInfo(derPath));
            IReadOnlyList<string> corruptDerReasons = inspector.Inspect(new FileInfo(corruptDerPath));
            IReadOnlyList<string> knownReasons = inspector.Inspect(new FileInfo(knownPath));
            IReadOnlyList<string> knownOldReasons = inspector.Inspect(new FileInfo(knownOldPath));
            IReadOnlyList<string> lockedReasons = inspector.Inspect(new FileInfo(lockedPath));
            IReadOnlyList<string> derP8Reasons = inspector.Inspect(new FileInfo(derP8Path));
            IReadOnlyList<string> encDerP8KnownReasons = inspector.Inspect(new FileInfo(encDerP8KnownPath));
            IReadOnlyList<string> encDerP8LockedReasons = inspector.Inspect(new FileInfo(encDerP8LockedPath));

            // Assert
            CollectionAssert.Contains(pemReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(pemReasons.ToList(), "NoPasswordRequired");
            CollectionAssert.Contains(pemBakReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(sccmPemReasons.ToList(), "HasPrivateKey");
            CollectionAssert.AreEquivalent(new[] { "HasPrivateKey", "NoPasswordRequired" }, standaloneKeyReasons.ToList());
            CollectionAssert.AreEquivalent(new[] { "HasPrivateKey", "NoPasswordRequired" }, standaloneDotKeyReasons.ToList());
            CollectionAssert.Contains(standaloneEncKeyReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(standaloneEncKeyReasons.ToList(), $"PasswordCracked: {KnownPfxPassword}");
            CollectionAssert.Contains(caFirstReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(caFirstReasons.ToList(), "NoPasswordRequired");
            CollectionAssert.Contains(caFirstReasons.ToList(), "Subject:CN=folder-triage-leaf.local");
            CollectionAssert.Contains(caFirstEncReasons.ToList(), $"PasswordCracked: {KnownPfxPassword}");
            CollectionAssert.Contains(caFirstEncReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(caFirstEncReasons.ToList(), "Subject:CN=folder-triage-leaf.local");
            CollectionAssert.Contains(pemCerReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(pemCerReasons.ToList(), "NoPasswordRequired");
            Assert.AreEqual(0, derReasons.Count);
            Assert.AreEqual(0, corruptDerReasons.Count);
            CollectionAssert.Contains(knownReasons.ToList(), $"PasswordCracked: {KnownPfxPassword}");
            CollectionAssert.Contains(knownReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(knownOldReasons.ToList(), $"PasswordCracked: {KnownPfxPassword}");
            CollectionAssert.Contains(knownOldReasons.ToList(), "HasPrivateKey");
            CollectionAssert.Contains(lockedReasons.ToList(), "HasPassword");
            CollectionAssert.AreEquivalent(new[] { "HasPrivateKey", "NoPasswordRequired" }, derP8Reasons.ToList());
            CollectionAssert.AreEquivalent(new[] { "HasPrivateKey", $"PasswordCracked: {KnownPfxPassword}" }, encDerP8KnownReasons.ToList());
            CollectionAssert.AreEquivalent(new[] { "HasPrivateKey", "HasPassword", "LookNearbyFor.txtFiles" }, encDerP8LockedReasons.ToList());
        }

        [TestMethod]
        public void EffectiveAccessEvaluator_WindowsRulesReadOnlyAndDenyAce()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows-only EffectiveAccessEvaluator test.");
            }

            // Arrange
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier sid = identity.User!;
            var ruleSecurity = new FileSecurity();
            ruleSecurity.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            ruleSecurity.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Write, AccessControlType.Deny));

            // Act
            AccessRights ruleRights = EffectiveAccessEvaluator.EvaluateRules(
                ruleSecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)),
                new HashSet<SecurityIdentifier> { sid });

            // Assert
            Assert.IsTrue(ruleRights.CanRead);
            Assert.IsFalse(ruleRights.CanWrite);
            Assert.AreNotEqual(0, EffectiveAccessEvaluator.NormalizeGenericMask(unchecked((int)0x80000000)) & (int)FileSystemRights.Read);
            Assert.AreNotEqual(0, EffectiveAccessEvaluator.NormalizeGenericMask(0x40000000) & (int)FileSystemRights.Write);
            Assert.AreNotEqual(0, EffectiveAccessEvaluator.NormalizeGenericMask(0x10000000) & (int)FileSystemRights.FullControl);

            var readOnlySecurity = new FileSecurity();
            readOnlySecurity.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Read, AccessControlType.Allow));
            AccessRights readOnlyRuleRights = EffectiveAccessEvaluator.EvaluateRules(
                readOnlySecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)),
                new HashSet<SecurityIdentifier> { sid });
            Assert.IsTrue(readOnlyRuleRights.CanRead);
            Assert.IsFalse(readOnlyRuleRights.CanWrite);
            Assert.IsFalse(readOnlyRuleRights.CanModify);

            var inheritOnlySecurity = new DirectorySecurity();
            inheritOnlySecurity.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.Modify,
                InheritanceFlags.ObjectInherit,
                PropagationFlags.InheritOnly,
                AccessControlType.Allow));
            AccessRights inheritOnlyRights = EffectiveAccessEvaluator.EvaluateRules(
                inheritOnlySecurity.GetAccessRules(true, true, typeof(SecurityIdentifier)),
                new HashSet<SecurityIdentifier> { sid });
            Assert.IsFalse(inheritOnlyRights.CanWrite);
            Assert.IsFalse(inheritOnlyRights.CanModify);

            using var temp = new TempDirectory();
            string writable = temp.WriteFile("rw.txt", "ok");
            string readOnly = temp.WriteFile("ro.txt", "locked");
            string deniedWrite = temp.WriteFile("deny.txt", "data");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);

            var evaluator = new EffectiveAccessEvaluator();
            Assert.AreEqual("RWM", evaluator.EvaluateDirectory(temp.FullPath).ToShortString());
            Assert.AreEqual("RWM", evaluator.EvaluateFile(new FileInfo(writable)).ToShortString());
            AccessRights roRights = evaluator.EvaluateFile(new FileInfo(readOnly));
            Assert.IsTrue(roRights.CanRead);
            Assert.IsFalse(roRights.CanWrite);

            var denyInfo = new FileInfo(deniedWrite);
            FileSecurity updated = denyInfo.GetAccessControl(AccessControlSections.Access);
            var denyRule = new FileSystemAccessRule(sid, FileSystemRights.Write, AccessControlType.Deny);
            try
            {
                updated.AddAccessRule(denyRule);
                denyInfo.SetAccessControl(updated);

                AccessRights deniedRights = evaluator.EvaluateFile(denyInfo);
                Assert.IsTrue(deniedRights.CanRead);
                Assert.IsFalse(deniedRights.CanWrite);
            }
            finally
            {
                updated.RemoveAccessRule(denyRule);
                denyInfo.SetAccessControl(updated);
            }
        }

        [TestMethod]
        public async Task Execute_TargetListDeduplicatesCommentsAndPluginLoaderLoadsOnWindows()
        {
            // Arrange
            using var temp = new TempDirectory();
            string targetListText = $"# comment\r\n\r\n{temp.FullPath}\\\n{temp.FullPath}\n";
            byte[] targetListBytes = Encoding.UTF8.GetBytes(targetListText);

            var mm = new TestMessageManager();
            IFilePlugin plugin = OperatingSystem.IsWindows()
                ? (IFilePlugin)new PluginLoader(mm).LoadPluginFromDisk("folder-triage")!
                : CreateMockedPlugin(mm);
            Assert.IsNotNull(plugin);

            using var job = MakeJob(new Dictionary<string, object>
            {
                ["inputlist"] = "targets-file-id",
                ["roots_only"] = true,
                ["default_rules_file"] = DefaultRulesFileId,
            });

            // Act
            int fetchedChunks = await ExecuteWithFilesAsync(plugin, mm, job, new Dictionary<string, byte[]>
            {
                [DefaultRulesFileId] = HostRulesBytes.Value,
                ["targets-file-id"] = targetListBytes,
            });
            Assert.AreEqual(2, fetchedChunks);

            // Assert
            List<JsonDocument> records = ParseNdJsonFindings(mm);
            try
            {
                Assert.AreEqual(1, records.Count);
                Assert.AreEqual("Directory", records[0].RootElement.GetProperty("kind").GetString());
                Assert.AreEqual("FolderAccess", records[0].RootElement.GetProperty("rule").GetString());
                Assert.AreEqual(temp.FullPath, records[0].RootElement.GetProperty("path").GetString());
                Assert.IsTrue(ParseResponses(mm).Any(r => r.completed && string.IsNullOrEmpty(r.status)));
            }
            finally
            {
                DisposeAll(records);
            }

            string commaDir = Path.Combine(temp.FullPath, "Legal, Tax");
            Directory.CreateDirectory(commaDir);
            var mmArray = new TestMessageManager();
            IFilePlugin arrayPlugin = CreateMockedPlugin(mmArray);
            using var arrayJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { commaDir, temp.FullPath },
                ["roots_only"] = true,
                ["default_rules_file"] = DefaultRulesFileId,
            }, taskId: "ft-array");

            await ExecuteWithFilesAsync(arrayPlugin, mmArray, arrayJob, DefaultRulesFileMap());

            List<JsonDocument> arrayRecords = ParseNdJsonFindings(mmArray);
            try
            {
                Assert.AreEqual(2, arrayRecords.Count);
                Assert.IsTrue(arrayRecords.All(r =>
                    r.RootElement.GetProperty("kind").GetString() == "Directory" &&
                    r.RootElement.GetProperty("rule").GetString() == "FolderAccess"));
                CollectionAssert.AreEquivalent(
                    new[] { commaDir, temp.FullPath },
                    arrayRecords.Select(r => r.RootElement.GetProperty("path").GetString()).ToArray());
            }
            finally
            {
                DisposeAll(arrayRecords);
            }

            Assert.IsTrue(FolderScanner.IsReparsePoint(FileAttributes.Directory | FileAttributes.ReparsePoint));
            Assert.IsFalse(FolderScanner.IsReparsePoint(FileAttributes.Directory));

            if (OperatingSystem.IsWindows())
            {
                using var junctionTemp = new TempDirectory();
                string realDir = Path.Combine(junctionTemp.FullPath, "real");
                string junctionDir = Path.Combine(junctionTemp.FullPath, "junction_loop");
                junctionTemp.WriteFile(Path.Combine("real", "id_rsa"), "ssh-key");
                using var mklink = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{junctionDir}\" \"{realDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                })!;
                string mklinkOut = mklink.StandardOutput.ReadToEnd();
                string mklinkErr = mklink.StandardError.ReadToEnd();
                mklink.WaitForExit(5000);
                if (mklink.ExitCode != 0)
                {
                    if ((mklinkOut + mklinkErr).Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    Assert.AreEqual(0, mklink.ExitCode, $"mklink /J failed: {mklinkOut} {mklinkErr}");
                }

                try
                {
                    var mmJunction = new TestMessageManager();
                    IFilePlugin junctionPlugin = CreateMockedPlugin(mmJunction);
                    using var junctionJob = MakeJob(new Dictionary<string, object>
                    {
                        ["targets"] = new[] { junctionTemp.FullPath },
                        ["interest"] = 3,
                        ["threads"] = 2,
                        ["default_rules_file"] = DefaultRulesFileId,
                    }, taskId: "ft-junction");

                    await ExecuteWithFilesAsync(junctionPlugin, mmJunction, junctionJob, DefaultRulesFileMap());

                    List<JsonDocument> jRecords = ParseNdJsonFindings(mmJunction);
                    try
                    {
                        List<string> keyPaths = jRecords
                            .Where(d => d.RootElement.GetProperty("kind").GetString() == "File")
                            .Select(d => d.RootElement.GetProperty("path").GetString()!)
                            .ToList();
                        Assert.AreEqual(1, keyPaths.Count);
                        Assert.IsTrue(keyPaths[0].Contains(Path.Combine("real", "id_rsa"), StringComparison.OrdinalIgnoreCase));
                        Assert.IsFalse(keyPaths[0].Contains("junction_loop", StringComparison.OrdinalIgnoreCase));
                    }
                    finally
                    {
                        DisposeAll(jRecords);
                    }
                }
                finally
                {
                    if (Directory.Exists(junctionDir))
                    {
                        Directory.Delete(junctionDir);
                    }
                }
            }
        }

        [TestMethod]
        [DataRow("{bad", "invalid_arguments")]
        [DataRow("{}", "invalid_arguments")]
        [DataRow("{\"targets\":\"C:\\\\\"}", "invalid_arguments")]
        [DataRow("{\"targets\":[]}", "invalid_arguments")]
        [DataRow("{\"targets\":[123]}", "invalid_arguments")]
        [DataRow("{\"inputlist\":123}", "invalid_arguments")]
        [DataRow("{\"targets\":[\"C:\\\\\"],\"interest\":9}", "invalid_interest")]
        [DataRow("{\"targets\":[\"C:\\\\\"],\"threads\":0}", "invalid_threads")]
        [DataRow("{\"targets\":[\"C:\\\\\"],\"timeout\":-1}", "invalid_timeout")]
        [DataRow("{\"targets\":[\"C:\\\\\"],\"rules_file\":123}", "invalid_rules")]
        [DataRow("{\"targets\":[\"C:\\\\\"],\"default_rules_file\":123}", "invalid_rules")]
        [DataRow("{\"targets\":[\"C:\\\\\"]}", "missing_rules")]
        public async Task Execute_InvalidParameters_ReturnsStructuredError(string rawParams, string expectedCode)
        {
            // Arrange
            var mm = new TestMessageManager();
            IPlugin plugin = CreateMockedPlugin(mm);
            using var job = MakeJob(rawParams);

            // Act
            await plugin.Execute(job);

            // Assert
            TaskResponse? resp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(resp);
            Assert.IsTrue(resp.completed);
            Assert.AreEqual("error", resp.status);
            using JsonDocument doc = JsonDocument.Parse(resp.user_output);
            Assert.AreEqual(expectedCode, doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task Execute_CancellationAndTimeout_StopPromptlyAndCompleteCleanly()
        {
            // Arrange
            using var temp = new TempDirectory();
            for (int i = 0; i < 40; i++)
            {
                temp.WriteFile(Path.Combine($"dir{i}", "sample.txt"), "hello");
            }

            using var firstHit = new ManualResetEventSlim(false);
            var mmCancel = new TestMessageManager();
            IFilePlugin cancelPlugin = CreateMockedPlugin(mmCancel, () => new StubAccessEvaluator(onDir: _ =>
            {
                firstHit.Set();
                Thread.Sleep(250);
                return new AccessRights(true, false, false);
            }));
            using var cancelJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["threads"] = 1,
                ["timeout"] = 30,
                ["default_rules_file"] = DefaultRulesFileId,
            });

            // Act (job cancellation)
            Task cancelTask = ExecuteWithFilesAsync(cancelPlugin, mmCancel, cancelJob, DefaultRulesFileMap());
            Assert.IsTrue(firstHit.Wait(TimeSpan.FromSeconds(5)));
            var swCancel = Stopwatch.StartNew();
            cancelJob.cancellationtokensource.Cancel();
            await cancelTask;
            swCancel.Stop();

            // Assert (job cancellation)
            Assert.IsTrue(swCancel.Elapsed < TimeSpan.FromSeconds(4), $"Cancel took too long: {swCancel.Elapsed}");
            Assert.IsTrue(ParseResponses(mmCancel).Any(r => r.completed && string.IsNullOrEmpty(r.status)));

            // Act (timeout)
            var mmTimeout = new TestMessageManager();
            IFilePlugin timeoutPlugin = CreateMockedPlugin(mmTimeout, () => new StubAccessEvaluator(onFile: _ =>
            {
                Thread.Sleep(400);
                return new AccessRights(true, false, false);
            }));
            string rules = """
                [{"EnumerationScope":"FileEnumeration","RuleName":"AllTxt","MatchAction":"Snaffle","MatchLocation":"FileExtension","WordListType":"Exact","WordList":["\\.txt"],"Triage":"Red"}]
                """;
            using var timeoutJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["threads"] = 1,
                ["timeout"] = 1,
                ["rules_file"] = "timeout-rules-id",
            });
            var swTimeout = Stopwatch.StartNew();
            await ExecuteWithFilesAsync(timeoutPlugin, mmTimeout, timeoutJob, new Dictionary<string, byte[]>
            {
                ["timeout-rules-id"] = Encoding.UTF8.GetBytes(rules),
            });
            swTimeout.Stop();

            // Assert (timeout)
            Assert.IsTrue(swTimeout.Elapsed < TimeSpan.FromSeconds(5), $"Timeout took too long: {swTimeout.Elapsed}");
            Assert.IsTrue(ParseResponses(mmTimeout).Any(r => r.completed && string.IsNullOrEmpty(r.status)));
        }

        [TestMethod]
        public async Task Execute_TransfersChunkedFilesAndCachesDefaultRulesInMemory()
        {
            // Arrange
            const int TestChunkSize = 4096;
            using var temp = new TempDirectory();
            temp.WriteFile("id_rsa", "ssh-key");
            using X509Certificate2 cert = CreateSelfSignedCert();
            File.WriteAllBytes(temp.Combine("known.pfx"), cert.Export(X509ContentType.Pfx, KnownPfxPassword));

            var mm = new TestMessageManager();
            IFilePlugin plugin = CreateMockedPlugin(mm, chunkSize: TestChunkSize);

            // Fail fast when inputlist is provided without cached or supplied rules (0 chunk requests)
            var mmMissing = new TestMessageManager();
            IFilePlugin freshPlugin = CreateMockedPlugin(mmMissing, chunkSize: TestChunkSize);
            using var missingJob = MakeJob(new Dictionary<string, object>
            {
                ["inputlist"] = "targets-id",
            }, taskId: "cache-missing");
            int missingChunks = await ExecuteWithFilesAsync(freshPlugin, mmMissing, missingJob, new Dictionary<string, byte[]>
            {
                ["targets-id"] = Encoding.UTF8.GetBytes(temp.FullPath),
            });
            Assert.AreEqual(0, missingChunks);
            TaskResponse missingResp = JsonSerializer.Deserialize<TaskResponse>(mmMissing.GetRecentOutput())!;
            Assert.AreEqual("error", missingResp.status);
            using (JsonDocument errDoc = JsonDocument.Parse(missingResp.user_output))
            {
                Assert.AreEqual("missing_rules", errDoc.RootElement.GetProperty("code").GetString());
            }

            // Invalid default_rules_file does not poison cache
            using var badJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["default_rules_file"] = "bad-rules-id",
            }, taskId: "cache-bad");
            await ExecuteWithFilesAsync(plugin, mm, badJob, new Dictionary<string, byte[]>
            {
                ["bad-rules-id"] = Encoding.UTF8.GetBytes(
                    """[{"EnumerationScope":"FileEnumeration","RuleName":"BadRelay","MatchAction":"Relay","RelayTargets":["DoesNotExist"],"MatchLocation":"FileName","WordListType":"Exact","WordList":["x"],"Triage":"Red"}]"""),
            });
            TaskResponse badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput())!;
            Assert.AreEqual("error", badResp.status);
            using (JsonDocument errDoc = JsonDocument.Parse(badResp.user_output))
            {
                Assert.AreEqual("invalid_rules", errDoc.RootElement.GetProperty("code").GetString());
            }

            // Run 1: multi-chunk default_rules_file delivery caches default catalog
            mm.taskResponses.Clear();
            using var seedJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["interest"] = 3,
                ["default_rules_file"] = DefaultRulesFileId,
            }, taskId: "cache-seed");
            int seedChunks = await ExecuteWithFilesAsync(plugin, mm, seedJob, DefaultRulesFileMap());
            Assert.IsTrue(seedChunks > 1, $"Expected multi-chunk transfer, got {seedChunks} chunk(s).");
            List<JsonDocument> seedFindings = ParseNdJsonFindings(mm);
            try
            {
                Assert.IsTrue(seedFindings.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith("id_rsa", StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                DisposeAll(seedFindings);
            }

            // Run 2: omit default_rules_file -> 0 chunk requests, still matches id_rsa and cracks known.pfx
            mm.taskResponses.Clear();
            using var cachedJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["interest"] = 2,
            }, taskId: "cache-hit");
            int cachedChunks = await ExecuteWithFilesAsync(plugin, mm, cachedJob);
            Assert.AreEqual(0, cachedChunks);
            List<JsonDocument> cachedFindings = ParseNdJsonFindings(mm);
            try
            {
                Assert.IsTrue(cachedFindings.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith("id_rsa", StringComparison.OrdinalIgnoreCase)));
                Assert.IsTrue(cachedFindings.Any(d =>
                    d.RootElement.GetProperty("path").GetString()!.EndsWith("known.pfx", StringComparison.OrdinalIgnoreCase)
                    && (d.RootElement.GetProperty("context").GetString() ?? string.Empty).Contains($"PasswordCracked: {KnownPfxPassword}", StringComparison.Ordinal)));
            }
            finally
            {
                DisposeAll(cachedFindings);
            }

            // Run 3: custom rules_file runs without overwriting cached default catalog
            mm.taskResponses.Clear();
            const string CustomOnly = """[{"EnumerationScope":"FileEnumeration","RuleName":"CustomNone","MatchAction":"Snaffle","MatchLocation":"FileName","WordListType":"Exact","WordList":["nope\\.txt"],"Triage":"Red"}]""";
            using var customJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["interest"] = 2,
                ["rules_file"] = "custom-only-id",
            }, taskId: "cache-custom");
            int customChunks = await ExecuteWithFilesAsync(plugin, mm, customJob, new Dictionary<string, byte[]>
            {
                ["custom-only-id"] = Encoding.UTF8.GetBytes(CustomOnly),
            });
            Assert.AreEqual(1, customChunks);
            List<JsonDocument> customFindings = ParseNdJsonFindings(mm);
            try
            {
                Assert.IsFalse(customFindings.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith("id_rsa", StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                DisposeAll(customFindings);
            }

            // Run 4: omit both -> cached default rules still intact with 0 chunk requests
            mm.taskResponses.Clear();
            using var afterCustomJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["interest"] = 3,
            }, taskId: "cache-after-custom");
            int afterCustomChunks = await ExecuteWithFilesAsync(plugin, mm, afterCustomJob);
            Assert.AreEqual(0, afterCustomChunks);
            List<JsonDocument> afterCustomFindings = ParseNdJsonFindings(mm);
            try
            {
                Assert.IsTrue(afterCustomFindings.Any(d => d.RootElement.GetProperty("path").GetString()!.EndsWith("id_rsa", StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                DisposeAll(afterCustomFindings);
            }
        }

        [TestMethod]
        public async Task HandleNextMessage_ValidatesDuplicateUnexpectedErrorAndCancellation()
        {
            // Arrange - duplicate chunk succeeds
            var mmDup = new TestMessageManager();
            IFilePlugin dupPlugin = CreateMockedPlugin(mmDup, chunkSize: 16);
            byte[] payload = Encoding.UTF8.GetBytes(
                """[{"EnumerationScope":"FileEnumeration","RuleName":"Ok","MatchAction":"Snaffle","MatchLocation":"FileName","WordListType":"Exact","WordList":["ok"],"Triage":"Red"}]""");
            using var temp = new TempDirectory();
            using var dupJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["rules_file"] = "dup-rules",
            }, taskId: "ft-dup");
            await dupPlugin.Execute(dupJob);
            int totalChunks = (payload.Length + 15) / 16;
            string c1 = Convert.ToBase64String(payload, 0, 16);
            await dupPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ft-dup", file_id = "dup-rules", total_chunks = totalChunks, chunk_num = 1, chunk_data = c1 });
            await dupPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ft-dup", file_id = "dup-rules", total_chunks = totalChunks, chunk_num = 1, chunk_data = c1 });
            for (int i = 2; i <= totalChunks; i++)
            {
                int offset = (i - 1) * 16;
                int count = Math.Min(16, payload.Length - offset);
                await dupPlugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "ft-dup",
                    file_id = "dup-rules",
                    total_chunks = totalChunks,
                    chunk_num = i,
                    chunk_data = Convert.ToBase64String(payload, offset, count),
                });
            }

            Assert.IsTrue(ParseResponses(mmDup).Any(r => r.completed && string.IsNullOrEmpty(r.status)));

            // Unexpected chunk fails with unexpected_chunk
            var mmOoo = new TestMessageManager();
            IFilePlugin oooPlugin = CreateMockedPlugin(mmOoo, chunkSize: 16);
            using var oooJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["rules_file"] = "ooo-rules",
            }, taskId: "ft-ooo");
            await oooPlugin.Execute(oooJob);
            await oooPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ft-ooo", file_id = "ooo-rules", total_chunks = 2, chunk_num = 2, chunk_data = c1 });
            using (JsonDocument oooErr = JsonDocument.Parse(JsonSerializer.Deserialize<TaskResponse>(mmOoo.GetRecentOutput())!.user_output))
            {
                Assert.AreEqual("unexpected_chunk", oooErr.RootElement.GetProperty("code").GetString());
            }

            // Server error status fails with server_error
            var mmSrv = new TestMessageManager();
            IFilePlugin srvPlugin = CreateMockedPlugin(mmSrv, chunkSize: 16);
            using var srvJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["rules_file"] = "srv-rules",
            }, taskId: "ft-srv");
            await srvPlugin.Execute(srvJob);
            await srvPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ft-srv", file_id = "srv-rules", status = "error" });
            using (JsonDocument srvErr = JsonDocument.Parse(JsonSerializer.Deserialize<TaskResponse>(mmSrv.GetRecentOutput())!.user_output))
            {
                Assert.AreEqual("server_error", srvErr.RootElement.GetProperty("code").GetString());
            }

            // Cancellation mid-transfer fails with cancelled
            var mmCancel = new TestMessageManager();
            IFilePlugin cancelPlugin = CreateMockedPlugin(mmCancel, chunkSize: 16);
            using var cancelJob = MakeJob(new Dictionary<string, object>
            {
                ["targets"] = new[] { temp.FullPath },
                ["rules_file"] = "cancel-rules",
            }, taskId: "ft-cancel");
            await cancelPlugin.Execute(cancelJob);
            cancelJob.cancellationtokensource.Cancel();
            await cancelPlugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ft-cancel", file_id = "cancel-rules", total_chunks = 2, chunk_num = 1, chunk_data = c1 });
            using (JsonDocument cancelErr = JsonDocument.Parse(JsonSerializer.Deserialize<TaskResponse>(mmCancel.GetRecentOutput())!.user_output))
            {
                Assert.AreEqual("cancelled", cancelErr.RootElement.GetProperty("code").GetString());
            }
        }
    }
}
