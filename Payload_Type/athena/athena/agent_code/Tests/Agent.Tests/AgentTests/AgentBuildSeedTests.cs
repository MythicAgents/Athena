using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Agent.Interfaces;
using Agent.Models;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class AgentBuildSeedTests
    {
        private const string SeedA = "11111111-2222-3333-4444-555555555555";
        private const string SeedB = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

        private class BaseArgs
        {
            public string a { get; set; } = "base";
        }

        private sealed class DerivedArgs : BaseArgs
        {
            public string b { get; set; } = "derived";

            [JsonPropertyName("explicit_name")]
            public string c { get; set; } = "explicit";
        }

        private sealed class GenericArgs<T>
        {
            public T? x { get; set; }
        }

        private sealed class PlainArgs
        {
            public string source { get; set; } = "a";
            public string destination { get; set; } = "b";
        }

        [TestCleanup]
        public void Cleanup()
        {
            AgentBuildSeed.Initialize(null);
        }

        [TestMethod]
        public void UnobfuscatedBuild_HasNoMarker_AndKeepsNames()
        {
            AgentBuildSeed.Initialize(SeedA);
            Assembly assembly = typeof(TaskResponse).Assembly;

            Assert.IsFalse(AgentBuildSeed.HasMarker(assembly));
            Assert.IsNull(AgentBuildSeed.OriginalName(typeof(TaskResponse).GetProperty(nameof(TaskResponse.user_output))!));
            Assert.IsNull(AgentBuildSeed.CompatibilityProblem(assembly));
            Assert.AreSame(typeof(TaskResponse).GetProperty(nameof(TaskResponse.user_output)), AgentBuildSeed.FindProperty(typeof(TaskResponse), "user_output"));
            Assert.IsNull(AgentBuildSeed.FindProperty(typeof(TaskResponse), "missing"));
        }

        [TestMethod]
        public void WireJson_RoundTripsUnobfuscatedTypes()
        {
            AgentBuildSeed.Initialize(SeedA);

            string json = WireJson.Serialize(new PlainArgs());
            Assert.IsTrue(json.Contains("\"source\":\"a\"", StringComparison.Ordinal));
            Assert.IsTrue(json.Contains("\"destination\":\"b\"", StringComparison.Ordinal));

            PlainArgs? roundTrip = WireJson.Deserialize<PlainArgs>("{\"source\":\"x\",\"destination\":\"y\"}");
            Assert.IsNotNull(roundTrip);
            Assert.AreEqual("x", roundTrip.source);
            Assert.AreEqual("y", roundTrip.destination);
        }

        [TestMethod]
        public void ParseMarkerEnvelope_RoundTripsValidV2Envelope()
        {
            var expected = new Dictionary<string, string>
            {
                ["Agent.CopyArgs::A"] = "source",
                ["Agent.Outer/Inner::B"] = "destination",
            };

            byte[] envelope = BuildMarkerEnvelope(SeedA, version: 2, expected);
            Dictionary<string, string>? parsed = AgentBuildSeed.ParseMarkerEnvelope(envelope, SeedA);

            Assert.IsNotNull(parsed);
            Assert.AreEqual(2, parsed.Count);
            Assert.AreEqual("source", parsed["Agent.CopyArgs::A"]);
            Assert.AreEqual("destination", parsed["Agent.Outer/Inner::B"]);
        }

        [TestMethod]
        public void ParseMarkerEnvelope_RejectsWrongSeedOrTamperedMac()
        {
            byte[] envelope = BuildMarkerEnvelope(SeedA, version: 2, new Dictionary<string, string> { ["T::a"] = "name" });

            Assert.IsNull(AgentBuildSeed.ParseMarkerEnvelope(envelope, SeedB));

            byte[] tampered = (byte[])envelope.Clone();
            tampered[^1] ^= 0xFF;
            Assert.IsNull(AgentBuildSeed.ParseMarkerEnvelope(tampered, SeedA));
            Assert.IsNull(AgentBuildSeed.ParseMarkerEnvelope(new byte[10], SeedA));
        }

        [TestMethod]
        public void ParseMarkerEnvelope_V1ReturnsEmptyMap()
        {
            byte[] envelope = BuildMarkerEnvelope(SeedA, version: 1, new Dictionary<string, string>());
            Dictionary<string, string>? parsed = AgentBuildSeed.ParseMarkerEnvelope(envelope, SeedA);

            Assert.IsNotNull(parsed);
            Assert.AreEqual(0, parsed.Count);
        }

        [TestMethod]
        public void RestoreJsonNames_HandlesDirectInheritedGenericAndExplicitJsonPropertyName()
        {
            AgentBuildSeed.Initialize(SeedA);
            Assembly testAssembly = typeof(DerivedArgs).Assembly;

            string baseTypeKey = typeof(BaseArgs).FullName!.Replace('+', '/');
            string derivedTypeKey = typeof(DerivedArgs).FullName!.Replace('+', '/');
            string genericTypeKey = typeof(GenericArgs<>).FullName!.Replace('+', '/');

            AgentBuildSeed.SetNameMapForTests(testAssembly, new Dictionary<string, string>
            {
                [$"{baseTypeKey}::a"] = "base_prop",
                [$"{derivedTypeKey}::b"] = "derived_prop",
                [$"{derivedTypeKey}::c"] = "should_not_override_attribute",
                [$"{genericTypeKey}::x"] = "value_prop",
            });

            string derivedJson = WireJson.Serialize(new DerivedArgs());
            Assert.IsTrue(derivedJson.Contains("\"base_prop\":\"base\"", StringComparison.Ordinal), derivedJson);
            Assert.IsTrue(derivedJson.Contains("\"derived_prop\":\"derived\"", StringComparison.Ordinal), derivedJson);
            Assert.IsTrue(derivedJson.Contains("\"explicit_name\":\"explicit\"", StringComparison.Ordinal), derivedJson);

            DerivedArgs? parsedDerived = WireJson.Deserialize<DerivedArgs>(
                "{\"base_prop\":\"b2\",\"derived_prop\":\"d2\",\"explicit_name\":\"e2\"}");
            Assert.IsNotNull(parsedDerived);
            Assert.AreEqual("b2", parsedDerived.a);
            Assert.AreEqual("d2", parsedDerived.b);
            Assert.AreEqual("e2", parsedDerived.c);

            string genericJson = WireJson.Serialize(new GenericArgs<int> { x = 42 });
            Assert.IsTrue(genericJson.Contains("\"value_prop\":42", StringComparison.Ordinal), genericJson);

            Assert.AreEqual(typeof(DerivedArgs).GetProperty(nameof(BaseArgs.a)), AgentBuildSeed.FindProperty(typeof(DerivedArgs), "base_prop"));
            Assert.AreEqual(typeof(DerivedArgs).GetProperty(nameof(DerivedArgs.b)), AgentBuildSeed.FindProperty(typeof(DerivedArgs), "derived_prop"));
        }

        [TestMethod]
        public void Initialize_ClearsCachedNameMaps()
        {
            Assembly testAssembly = typeof(PlainArgs).Assembly;
            AgentBuildSeed.Initialize(SeedA);
            AgentBuildSeed.SetNameMapForTests(testAssembly, new Dictionary<string, string>());
            Assert.IsTrue(AgentBuildSeed.HasMarker(testAssembly));

            AgentBuildSeed.Initialize(SeedB);
            Assert.IsFalse(AgentBuildSeed.HasMarker(testAssembly));
        }

        [TestMethod]
        public void EvaluateCompatibility_CoversAllObfuscatedAndUnobfuscatedCombinations()
        {
            const string seededModelsA = "QModelsA1234";
            const string seededModelsB = "ZModelsB5678";

            // Obfuscated payload A
            Assert.IsNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { seededModelsA }, pluginHasSeedMarker: true, payloadObfuscated: true, seededModelsA, requireContract: true));
            Assert.IsNotNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { "Agent.Models" }, pluginHasSeedMarker: false, payloadObfuscated: true, seededModelsA, requireContract: false));
            Assert.IsNotNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { "Agent.Models" }, pluginHasSeedMarker: false, payloadObfuscated: true, seededModelsA, requireContract: true));
            Assert.IsNotNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { seededModelsB }, pluginHasSeedMarker: false, payloadObfuscated: true, seededModelsA, requireContract: true));
            Assert.IsNotNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { seededModelsA }, pluginHasSeedMarker: false, payloadObfuscated: true, seededModelsA, requireContract: false));
            Assert.IsNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { "System.Runtime", "ThirdPartyLib" }, pluginHasSeedMarker: false, payloadObfuscated: true, seededModelsA, requireContract: false));

            // Unobfuscated payload
            Assert.IsNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { "Agent.Models" }, pluginHasSeedMarker: false, payloadObfuscated: false, "Agent.Models", requireContract: true));
            Assert.IsNotNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { seededModelsA }, pluginHasSeedMarker: true, payloadObfuscated: false, "Agent.Models", requireContract: true));
            Assert.IsNotNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { seededModelsB }, pluginHasSeedMarker: false, payloadObfuscated: false, "Agent.Models", requireContract: true));
            Assert.IsNull(AgentBuildSeed.EvaluateCompatibility(
                new HashSet<string> { "System.Runtime", "ThirdPartyLib" }, pluginHasSeedMarker: false, payloadObfuscated: false, "Agent.Models", requireContract: false));
        }

        [TestMethod]
        public void CompatibilityProblem_RawBytes_InspectsPeWithoutLoading()
        {
            AgentBuildSeed.Initialize(SeedA);

            byte[] testAssemblyBytes = File.ReadAllBytes(typeof(AgentBuildSeedTests).Assembly.Location);
            Assert.IsNull(AgentBuildSeed.CompatibilityProblem(testAssemblyBytes, requireContract: true));

            byte[] modelsAssemblyBytes = File.ReadAllBytes(typeof(TaskResponse).Assembly.Location);
            Assert.IsNull(AgentBuildSeed.CompatibilityProblem(modelsAssemblyBytes, requireContract: false));
            Assert.IsNotNull(AgentBuildSeed.CompatibilityProblem(modelsAssemblyBytes, requireContract: true));

            // Non-PE bytes return null so AssemblyLoadContext reports the normal BadImageFormatException.
            Assert.IsNull(AgentBuildSeed.CompatibilityProblem(Encoding.UTF8.GetBytes("not a pe"), requireContract: true));
        }

        [TestMethod]
        public void StructuredOutputAndPluginJsonContexts_AllSerializablePropertiesDeclareExplicitJsonPropertyName()
        {
            var violations = new List<string>();
            var visitedTypes = new HashSet<Type>();
            int checkedContexts = 0;
            int checkedDtoTypes = 0;
            var discoveredPluginAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var auditedContextPluginAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void ValidateContext(Type contextType)
            {
                checkedContexts++;
                PropertyInfo? defaultProp = contextType.GetProperty("Default", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (defaultProp?.GetValue(null) is not JsonSerializerContext defaultContext)
                {
                    violations.Add($"{contextType.Assembly.GetName().Name}:{contextType.FullName} missing static Default JsonSerializerContext instance.");
                    return;
                }

                PropertyInfo[] typeInfoProps = contextType
                    .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Where(p => p.PropertyType.IsGenericType
                        && p.PropertyType.GetGenericTypeDefinition() == typeof(JsonTypeInfo<>))
                    .ToArray();

                if (typeInfoProps.Length == 0)
                {
                    violations.Add($"{contextType.Assembly.GetName().Name}:{contextType.FullName} has no source-generated JsonTypeInfo<T> properties.");
                    return;
                }

                var contextDtoTypes = new HashSet<Type>();
                foreach (PropertyInfo typeInfoProp in typeInfoProps)
                {
                    if (typeInfoProp.GetValue(defaultContext) is null)
                    {
                        violations.Add($"{contextType.FullName}.{typeInfoProp.Name} returned null JsonTypeInfo.");
                        continue;
                    }

                    Type targetType = typeInfoProp.PropertyType.GetGenericArguments()[0];
                    CollectDtoTypes(targetType, visitedTypes, contextDtoTypes);
                }

                foreach (Type dtoType in contextDtoTypes)
                {
                    checkedDtoTypes++;
                    ValidateDtoProperties(dtoType, violations);
                }
            }

            // 1. Validate Agent.Models structured output and custom browser contexts.
            ValidateContext(typeof(StructuredOutputJsonContext));
            ValidateContext(typeof(CustomBrowserResponseJsonContext));

            // 2. Load and validate every project assembly referenced by Agent.Tests without swallowing load failures.
            HashSet<string> referencedProjects = GetReferencedProjectAssemblyNames();
            foreach (string projectName in referencedProjects.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            {
                string dllPath = Path.Combine(AppContext.BaseDirectory, $"{projectName}.dll");
                Assert.IsTrue(File.Exists(dllPath), $"Referenced project assembly '{projectName}' was not found at '{dllPath}'.");

                AssemblyName asmName = AssemblyName.GetAssemblyName(dllPath);
                Assembly asm = Assembly.Load(asmName);
                Type[] types = asm.GetTypes();

                bool isPluginAssembly = types.Any(t =>
                    t.IsClass && !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
                if (!isPluginAssembly)
                {
                    continue;
                }

                discoveredPluginAssemblies.Add(projectName);
                foreach (Type contextType in types.Where(t =>
                    t.IsClass && !t.IsAbstract && typeof(JsonSerializerContext).IsAssignableFrom(t)))
                {
                    ValidateContext(contextType);
                    auditedContextPluginAssemblies.Add(projectName);
                }
            }

            string[] requiredPlatformPlugins = ["read-info-plist", "inject-shellcode-linux", "applescript", "keychain"];
            foreach (string requiredPlugin in requiredPlatformPlugins)
            {
                Assert.IsTrue(
                    discoveredPluginAssemblies.Contains(requiredPlugin),
                    $"Expected plugin assembly '{requiredPlugin}' to be discovered.");
                Assert.IsTrue(
                    auditedContextPluginAssemblies.Contains(requiredPlugin),
                    $"Expected plugin assembly '{requiredPlugin}' to have an audited JsonSerializerContext.");
            }

            Assert.IsTrue(discoveredPluginAssemblies.Count >= 60, $"Expected at least 60 plugin assemblies, found {discoveredPluginAssemblies.Count}.");
            Assert.IsTrue(checkedContexts >= 60, $"Expected at least 60 JsonSerializerContext types, found {checkedContexts}.");
            Assert.IsTrue(checkedDtoTypes >= 50, $"Expected at least 50 DTO types, found {checkedDtoTypes}.");
            Assert.AreEqual(
                0,
                violations.Count,
                $"Obfuscation-safety JSON contract violations:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
        }

        private static HashSet<string> GetReferencedProjectAssemblyNames()
        {
            string testAssemblyName = typeof(AgentBuildSeedTests).Assembly.GetName().Name!;
            string depsJsonPath = Path.Combine(AppContext.BaseDirectory, $"{testAssemblyName}.deps.json");
            Assert.IsTrue(File.Exists(depsJsonPath), $"Expected test dependency manifest at '{depsJsonPath}'.");

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(depsJsonPath));
            var projectAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (doc.RootElement.TryGetProperty("libraries", out JsonElement libraries))
            {
                foreach (JsonProperty library in libraries.EnumerateObject())
                {
                    if (!library.Value.TryGetProperty("type", out JsonElement typeProp)
                        || !string.Equals(typeProp.GetString(), "project", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int slashIndex = library.Name.IndexOf('/');
                    string assemblyName = slashIndex >= 0 ? library.Name[..slashIndex] : library.Name;
                    if (!string.Equals(assemblyName, testAssemblyName, StringComparison.OrdinalIgnoreCase))
                    {
                        projectAssemblies.Add(assemblyName);
                    }
                }
            }

            return projectAssemblies;
        }

        private static void CollectDtoTypes(Type type, HashSet<Type> globalVisited, HashSet<Type> collected)
        {
            if (type.IsArray)
            {
                if (type.GetElementType() is Type elementType)
                {
                    CollectDtoTypes(elementType, globalVisited, collected);
                }
                return;
            }

            if (Nullable.GetUnderlyingType(type) is Type underlying)
            {
                CollectDtoTypes(underlying, globalVisited, collected);
                return;
            }

            if (type.IsGenericType)
            {
                foreach (Type arg in type.GetGenericArguments())
                {
                    CollectDtoTypes(arg, globalVisited, collected);
                }

                if (IsFrameworkType(type))
                {
                    return;
                }
            }

            if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
                || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
                || type == typeof(Guid) || type == typeof(object) || IsFrameworkType(type))
            {
                return;
            }

            if (!globalVisited.Add(type))
            {
                return;
            }

            collected.Add(type);

            foreach (PropertyInfo prop in GetSerializableDtoProperties(type))
            {
                CollectDtoTypes(prop.PropertyType, globalVisited, collected);
            }
        }

        private static IEnumerable<PropertyInfo> GetSerializableDtoProperties(Type dtoType)
        {
            foreach (PropertyInfo prop in dtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0 || !prop.CanRead)
                {
                    continue;
                }

                if (prop.DeclaringType == typeof(TaskResponse))
                {
                    continue;
                }

                JsonIgnoreAttribute? ignoreAttr = prop.GetCustomAttribute<JsonIgnoreAttribute>();
                if (ignoreAttr is not null && ignoreAttr.Condition == JsonIgnoreCondition.Always)
                {
                    continue;
                }

                yield return prop;
            }
        }

        private static void ValidateDtoProperties(Type dtoType, List<string> violations)
        {
            foreach (PropertyInfo prop in GetSerializableDtoProperties(dtoType))
            {
                JsonPropertyNameAttribute? nameAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
                if (nameAttr is null || string.IsNullOrWhiteSpace(nameAttr.Name))
                {
                    violations.Add($"{dtoType.Assembly.GetName().Name}:{dtoType.FullName}.{prop.Name} is missing [JsonPropertyName].");
                }
            }
        }

        private static bool IsFrameworkType(Type type)
        {
            string? ns = type.Namespace;
            return ns is not null
                && (ns.StartsWith("System", StringComparison.Ordinal)
                    || ns.StartsWith("Microsoft", StringComparison.Ordinal));
        }

        private static byte[] BuildMarkerEnvelope(string seed, byte version, Dictionary<string, string> entries)
        {
            byte[] key = Encoding.UTF8.GetBytes(seed);
            byte[] token = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("obfuscar:seed-marker:token"));
            byte[] macKey = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("obfuscar:seed-marker:mac-key"));
            byte[] encKey = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("obfuscar:seed-marker:enc-key"));

            using var plainStream = new MemoryStream();
            using (var writer = new BinaryWriter(plainStream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(version);
                if (version >= 2)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        writer.Write($"hdr{i}");
                    }

                    writer.Write(entries.Count);
                    foreach (KeyValuePair<string, string> kvp in entries)
                    {
                        string[] parts = kvp.Key.Split("::", 2);
                        writer.Write(parts[0]);
                        writer.Write(parts[1]);
                        writer.Write(kvp.Value);
                    }
                }
            }

            byte[] iv = new byte[16];
            RandomNumberGenerator.Fill(iv);
            using var aes = Aes.Create();
            aes.Key = encKey;
            byte[] ciphertext = aes.EncryptCbc(plainStream.ToArray(), iv, PaddingMode.PKCS7);

            using var envStream = new MemoryStream();
            envStream.Write(token);
            envStream.Write(iv);
            envStream.Write(ciphertext);
            byte[] mac = HMACSHA256.HashData(macKey, envStream.ToArray());
            envStream.Write(mac);
            return envStream.ToArray();
        }
    }
}
