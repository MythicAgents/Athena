using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Agent.Models
{
    /// <summary>
    /// Reads the marker that the Obfuscar fork embeds in every assembly it obfuscates with the payload UUID as seed.
    /// The marker is an AES-256-CBC + HMAC-SHA256 envelope, so this needs only the BCL. In unobfuscated builds no
    /// assembly carries the marker and every member here is a no-op.
    /// </summary>
    public static class AgentBuildSeed
    {
        private const byte MarkerPayloadVersion = 2;
        private const int ResourceNameHashBytes = 12;
        private const int TokenLength = 32;
        private const int IvLength = 16;
        private const int MinCiphertextLength = 16;
        private const int MacLength = 32;
        private const int IdentityHeaderStringCount = 8;
        private const string UnobfuscatedContractAssembly = "Agent.Models";

        // Assemblies without a marker map to null.
        private static readonly Dictionary<Assembly, Dictionary<string, string>?> NameMaps = new();
        private static readonly object NameMapsLock = new();
        private static string? _seed;

        /// <summary>The payload UUID, which is the seed the payload's assemblies were obfuscated with.</summary>
        public static string? Seed
        {
            get
            {
                lock (NameMapsLock)
                {
                    return _seed;
                }
            }
        }

        public static void Initialize(string? seed)
        {
            lock (NameMapsLock)
            {
                _seed = seed;
                NameMaps.Clear();
            }
        }

        /// <summary>Original name of a renamed property or field, or <c>null</c> when it was never renamed.</summary>
        public static string? OriginalName(MemberInfo member)
        {
            ArgumentNullException.ThrowIfNull(member);

            Type? declaringType = member.DeclaringType;
            if (declaringType is null)
            {
                return null;
            }

            Dictionary<string, string>? map = GetNameMap(declaringType.Assembly);
            if (map is null)
            {
                return null;
            }

            return map.TryGetValue(Key(declaringType, member.Name), out string? original) ? original : null;
        }

        /// <summary>
        /// Property of <paramref name="type"/> whose original name was <paramref name="originalName"/>.
        /// </summary>
        public static PropertyInfo? FindProperty(Type type, string originalName)
        {
            ArgumentNullException.ThrowIfNull(type);

            foreach (PropertyInfo property in type.GetProperties())
            {
                string? original = OriginalName(property);
                if (original == originalName || (original is null && property.Name == originalName))
                {
                    return property;
                }
            }

            return null;
        }

        /// <summary>
        /// Whether <paramref name="assembly"/> was obfuscated with the payload's seed. False in unobfuscated builds.
        /// </summary>
        public static bool HasMarker(Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            return GetNameMap(assembly) is not null;
        }

        /// <summary>
        /// Why <paramref name="plugin"/> cannot run in this payload, or <c>null</c> when it can. An obfuscated
        /// payload only hosts plugins obfuscated with the same seed, because the plugin contract types are renamed.
        /// When <paramref name="requireContract"/> is false, assemblies that do not reference the Athena contract
        /// (such as third-party libraries) are accepted.
        /// </summary>
        public static string? CompatibilityProblem(Assembly plugin, bool requireContract = false)
        {
            ArgumentNullException.ThrowIfNull(plugin);

            var referencedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AssemblyName reference in plugin.GetReferencedAssemblies())
            {
                if (!string.IsNullOrEmpty(reference.Name))
                {
                    referencedNames.Add(reference.Name);
                }
            }

            return EvaluateCompatibility(
                referencedNames,
                pluginHasSeedMarker: HasMarker(plugin),
                payloadObfuscated: HasMarker(typeof(AgentBuildSeed).Assembly),
                currentContractAssembly: typeof(AgentBuildSeed).Assembly.GetName().Name ?? UnobfuscatedContractAssembly,
                requireContract: requireContract);
        }

        /// <summary>
        /// Inspects raw assembly bytes via PE metadata without loading the assembly into any
        /// <see cref="System.Runtime.Loader.AssemblyLoadContext"/>, returning why it cannot run in this payload
        /// or <c>null</c> when it can.
        /// </summary>
        public static string? CompatibilityProblem(byte[] assemblyBytes, bool requireContract = false)
        {
            return CompatibilityProblem(assemblyBytes, requireContract, out _);
        }

        /// <summary>
        /// Inspects raw assembly bytes via PE metadata in a single pass, returning why the assembly cannot run
        /// in this payload (or <c>null</c> when compatible) and extracting its simple assembly name when present.
        /// </summary>
        public static string? CompatibilityProblem(byte[] assemblyBytes, bool requireContract, out string? assemblySimpleName)
        {
            ArgumentNullException.ThrowIfNull(assemblyBytes);
            assemblySimpleName = null;

            try
            {
                using var stream = new MemoryStream(assemblyBytes, writable: false);
                using var peReader = new PEReader(stream);
                if (!peReader.HasMetadata)
                {
                    return null;
                }

                MetadataReader reader = peReader.GetMetadataReader();
                if (reader.IsAssembly)
                {
                    assemblySimpleName = reader.GetString(reader.GetAssemblyDefinition().Name);
                }

                HashSet<string> referencedNames = ReadAssemblyReferenceNames(reader);
                bool hasMarker = HasValidMarkerInPe(peReader, reader, Seed);

                return EvaluateCompatibility(
                    referencedNames,
                    pluginHasSeedMarker: hasMarker,
                    payloadObfuscated: HasMarker(typeof(AgentBuildSeed).Assembly),
                    currentContractAssembly: typeof(AgentBuildSeed).Assembly.GetName().Name ?? UnobfuscatedContractAssembly,
                    requireContract: requireContract);
            }
            catch (BadImageFormatException)
            {
                // Let AssemblyLoadContext report the standard load failure for non-PE or corrupt inputs.
                return null;
            }
        }

        internal static string? EvaluateCompatibility(
            IReadOnlySet<string> referencedNames,
            bool pluginHasSeedMarker,
            bool payloadObfuscated,
            string currentContractAssembly,
            bool requireContract)
        {
            bool referencesCurrentContract = referencedNames.Contains(currentContractAssembly);
            bool referencesUnobfuscatedContract = referencedNames.Contains(UnobfuscatedContractAssembly);

            if (payloadObfuscated)
            {
                if (referencesUnobfuscatedContract)
                {
                    return "Plugin is unobfuscated but this payload is obfuscated. Obfuscated payloads can only load plugins obfuscated with the same payload UUID; rebuild the plugin from this payload's build.";
                }

                if ((referencesCurrentContract || requireContract) && (!referencesCurrentContract || !pluginHasSeedMarker))
                {
                    return "Plugin was not built from this payload. Obfuscated payloads can only load plugins obfuscated with the same payload UUID; rebuild the plugin from this payload's build.";
                }

                return null;
            }

            if (pluginHasSeedMarker)
            {
                return "Plugin is obfuscated but this payload is not. Load an unobfuscated build of the plugin.";
            }

            if (requireContract && !referencesCurrentContract)
            {
                return "Plugin does not reference this payload's contract assembly (it may be obfuscated for another payload). Load an unobfuscated build of the plugin.";
            }

            return null;
        }

        /// <summary>
        /// Restores the original property names on a reflection-created JSON contract. Used by
        /// <see cref="WireJson"/>; System.Text.Json has no global hook for its default overloads.
        /// </summary>
        public static void RestoreJsonNames(JsonTypeInfo typeInfo)
        {
            ArgumentNullException.ThrowIfNull(typeInfo);

            foreach (JsonPropertyInfo property in typeInfo.Properties)
            {
                if (property.AttributeProvider is MemberInfo member)
                {
                    if (member.IsDefined(typeof(JsonPropertyNameAttribute), inherit: true))
                    {
                        continue;
                    }

                    string? original = OriginalName(member);
                    if (original is not null)
                    {
                        property.Name = original;
                    }

                    continue;
                }

                Dictionary<string, string>? map = GetNameMap(typeInfo.Type.Assembly);
                if (map is not null && map.TryGetValue(Key(typeInfo.Type, property.Name), out string? fallback))
                {
                    property.Name = fallback;
                }
            }
        }

        internal static void SetNameMapForTests(Assembly assembly, Dictionary<string, string>? map)
        {
            lock (NameMapsLock)
            {
                NameMaps[assembly] = map;
            }
        }

        internal static string ComputeMarkerResourceName(string seed)
        {
            byte[] key = Encoding.UTF8.GetBytes(seed);
            byte[] hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("obfuscar:seed-marker:name"));
            return Convert.ToHexString(hash, 0, ResourceNameHashBytes).ToLowerInvariant();
        }

        internal static Dictionary<string, string>? ParseMarkerEnvelope(byte[] envelope, string seed)
        {
            if (string.IsNullOrEmpty(seed) || envelope.Length < TokenLength + IvLength + MinCiphertextLength + MacLength)
            {
                return null;
            }

            byte[] key = Encoding.UTF8.GetBytes(seed);
            int macOffset = envelope.Length - MacLength;
            byte[] expectedToken = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("obfuscar:seed-marker:token"));
            byte[] macKey = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("obfuscar:seed-marker:mac-key"));
            if (!CryptographicOperations.FixedTimeEquals(envelope.AsSpan(0, TokenLength), expectedToken)
                || !CryptographicOperations.FixedTimeEquals(envelope.AsSpan(macOffset), HMACSHA256.HashData(macKey, envelope.AsSpan(0, macOffset))))
            {
                return null;
            }

            try
            {
                using var aes = Aes.Create();
                aes.Key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("obfuscar:seed-marker:enc-key"));
                byte[] plaintext = aes.DecryptCbc(
                    envelope.AsSpan(TokenLength + IvLength, macOffset - TokenLength - IvLength),
                    envelope.AsSpan(TokenLength, IvLength),
                    PaddingMode.PKCS7);

                return ReadNameTable(plaintext);
            }
            catch (CryptographicException)
            {
                return null;
            }
            catch (EndOfStreamException)
            {
                return null;
            }
        }

        private static Dictionary<string, string> ReadNameTable(byte[] plaintext)
        {
            using var reader = new BinaryReader(new MemoryStream(plaintext), Encoding.UTF8);
            if (reader.ReadByte() < MarkerPayloadVersion)
            {
                return new Dictionary<string, string>();
            }

            // Eight assembly identity/version strings precede the name table.
            for (int i = 0; i < IdentityHeaderStringCount; i++)
            {
                reader.ReadString();
            }

            var map = new Dictionary<string, string>();
            int count = reader.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                string typeName = reader.ReadString();
                string memberName = reader.ReadString();
                map[typeName + "::" + memberName] = reader.ReadString();
            }

            return map;
        }

        private static Dictionary<string, string>? GetNameMap(Assembly assembly)
        {
            lock (NameMapsLock)
            {
                if (!NameMaps.TryGetValue(assembly, out Dictionary<string, string>? map))
                {
                    map = ReadNameMap(assembly, _seed);
                    NameMaps[assembly] = map;
                }

                return map;
            }
        }

        // Obfuscar writes nested types as Outer/Inner and generic definitions without type arguments.
        private static string Key(Type type, string memberName)
        {
            Type keyType = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
            return keyType.FullName?.Replace('+', '/') + "::" + memberName;
        }

        private static Dictionary<string, string>? ReadNameMap(Assembly assembly, string? seed)
        {
            if (string.IsNullOrEmpty(seed))
            {
                return null;
            }

            string resourceName = ComputeMarkerResourceName(seed);
            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                return null;
            }

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ParseMarkerEnvelope(ms.ToArray(), seed);
        }

        private static HashSet<string> ReadAssemblyReferenceNames(MetadataReader reader)
        {
            var referencedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AssemblyReferenceHandle handle in reader.AssemblyReferences)
            {
                AssemblyReference reference = reader.GetAssemblyReference(handle);
                string name = reader.GetString(reference.Name);
                if (!string.IsNullOrEmpty(name))
                {
                    referencedNames.Add(name);
                }
            }

            return referencedNames;
        }

        private static bool HasValidMarkerInPe(PEReader peReader, MetadataReader reader, string? seed)
        {
            if (string.IsNullOrEmpty(seed))
            {
                return false;
            }

            string resourceName = ComputeMarkerResourceName(seed);
            byte[]? envelope = ReadEmbeddedResource(peReader, reader, resourceName);
            return envelope is not null && ParseMarkerEnvelope(envelope, seed) is not null;
        }

        private static byte[]? ReadEmbeddedResource(PEReader peReader, MetadataReader reader, string resourceName)
        {
            CorHeader? corHeader = peReader.PEHeaders.CorHeader;
            if (corHeader is null || corHeader.ResourcesDirectory.Size <= 0)
            {
                return null;
            }

            PEMemoryBlock resourcesBlock = peReader.GetSectionData(corHeader.ResourcesDirectory.RelativeVirtualAddress);
            foreach (ManifestResourceHandle handle in reader.ManifestResources)
            {
                ManifestResource resource = reader.GetManifestResource(handle);
                if (!resource.Implementation.IsNil)
                {
                    continue;
                }

                if (!string.Equals(reader.GetString(resource.Name), resourceName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (resource.Offset > (uint)resourcesBlock.Length - sizeof(int))
                {
                    return null;
                }

                int offset = (int)resource.Offset;
                BlobReader blobReader = resourcesBlock.GetReader(offset, resourcesBlock.Length - offset);
                int length = blobReader.ReadInt32();
                if (length < 0 || length > blobReader.RemainingBytes)
                {
                    return null;
                }

                return blobReader.ReadBytes(length);
            }

            return null;
        }
    }
}
