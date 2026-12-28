using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using Microsoft.Win32;
using reg;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Serialization;

namespace reg
{
    internal enum RegValueKind
    {
        Unknown,
        String,
        ExpandString,
        Binary,
        DWord,
        MultiString,
        QWord,
    }

    internal interface IRegistryKeyAdapter : IDisposable
    {
        string[] GetSubKeyNames();
        string[] GetValueNames();
        RegValueKind GetValueKind(string name);
        object? GetValue(string name);
        void SetValue(string name, object value, RegValueKind valueKind);
        void DeleteValue(string name, bool throwOnMissingValue);
    }

    internal delegate (IRegistryKeyAdapter? Key, string Error) RegistryKeyOpener(
        string host,
        string hive,
        string subKeyPath,
        string fullKeyPath,
        bool writable,
        bool createIfMissing);

    [SupportedOSPlatform("windows")]
    internal sealed class WindowsRegistryKeyAdapter : IRegistryKeyAdapter
    {
        private readonly RegistryKey? _baseKey;
        private readonly RegistryKey _key;

        public WindowsRegistryKeyAdapter(RegistryKey? baseKey, RegistryKey key)
        {
            _baseKey = baseKey;
            _key = key;
        }

        public string[] GetSubKeyNames() => _key.GetSubKeyNames();
        public string[] GetValueNames() => _key.GetValueNames();
        public RegValueKind GetValueKind(string name) => FromWin32(_key.GetValueKind(name));
        public object? GetValue(string name) => _key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        public void SetValue(string name, object value, RegValueKind valueKind) => _key.SetValue(name, value, ToWin32(valueKind));
        public void DeleteValue(string name, bool throwOnMissingValue) => _key.DeleteValue(name, throwOnMissingValue);

        public void Dispose()
        {
            _key.Dispose();
            if (_baseKey is not null && !ReferenceEquals(_baseKey, _key))
            {
                _baseKey.Dispose();
            }
        }

        private static RegValueKind FromWin32(RegistryValueKind kind) => kind switch
        {
            RegistryValueKind.String => RegValueKind.String,
            RegistryValueKind.ExpandString => RegValueKind.ExpandString,
            RegistryValueKind.Binary => RegValueKind.Binary,
            RegistryValueKind.DWord => RegValueKind.DWord,
            RegistryValueKind.MultiString => RegValueKind.MultiString,
            RegistryValueKind.QWord => RegValueKind.QWord,
            _ => RegValueKind.Unknown,
        };

        private static RegistryValueKind ToWin32(RegValueKind kind) => kind switch
        {
            RegValueKind.String => RegistryValueKind.String,
            RegValueKind.ExpandString => RegistryValueKind.ExpandString,
            RegValueKind.Binary => RegistryValueKind.Binary,
            RegValueKind.DWord => RegistryValueKind.DWord,
            RegValueKind.MultiString => RegistryValueKind.MultiString,
            RegValueKind.QWord => RegistryValueKind.QWord,
            _ => RegistryValueKind.Unknown,
        };
    }
}

namespace Agent
{
    internal sealed class RegValueOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("value")]
        public string Value { get; set; } = string.Empty;
    }

    internal sealed class RegQueryOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = "query";

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("hive")]
        public string Hive { get; set; } = string.Empty;

        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("subkeys")]
        public List<string> Subkeys { get; set; } = new();

        [JsonPropertyName("values")]
        public List<RegValueOutput> Values { get; set; } = new();
    }

    internal sealed class RegAddOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = "add";

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("hive")]
        public string Hive { get; set; } = string.Empty;

        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("added")]
        public bool Added { get; set; }
    }

    internal sealed class RegDeleteOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = "delete";

        [JsonPropertyName("host")]
        public string Host { get; set; } = string.Empty;

        [JsonPropertyName("hive")]
        public string Hive { get; set; } = string.Empty;

        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("deleted")]
        public bool Deleted { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(RegQueryOutput))]
    [JsonSerializable(typeof(RegAddOutput))]
    [JsonSerializable(typeof(RegDeleteOutput))]
    internal partial class RegJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private static readonly Dictionary<string, string> HiveAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["HKEY_LOCAL_MACHINE"] = "HKLM",
            ["HKEY_CURRENT_USER"] = "HKCU",
            ["HKEY_USERS"] = "HKU",
            ["HKEY_CURRENT_CONFIG"] = "HKCC",
            ["HKEY_CLASSES_ROOT"] = "HKCR",
        };

        public string Name => "reg";
        private readonly IMessageManager _messageManager;
        private readonly RegistryKeyOpener? _customOpener;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            _messageManager = messageManager;
        }

        internal Plugin(IMessageManager messageManager, RegistryKeyOpener customOpener)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(customOpener);
            _messageManager = messageManager;
            _customOpener = customOpener;
        }

        public Task Execute(ServerJob job)
        {
            if (_customOpener is null && !OperatingSystem.IsWindows())
            {
                _messageManager.WriteError(job.task.id, "Registry operations are only supported on Windows.", "unsupported_platform");
                return Task.CompletedTask;
            }

            if (!TryParseArgs(job.task.parameters, out RegArgs? args, out string action, out string argError, out string argErrorCode))
            {
                _messageManager.WriteError(job.task.id, argError, argErrorCode);
                return Task.CompletedTask;
            }

            ParseKeyPath(args!.keyPath!, out string hive, out string subKeyPath, out string normalizedPath);
            string host = (args.hostName ?? string.Empty).Trim();
            bool createIfMissing = action == "add";
            bool writable = action is "add" or "delete";

            (IRegistryKeyAdapter? rk, string openError) = OpenKey(host, hive, subKeyPath, normalizedPath, writable, createIfMissing);
            if (rk is null)
            {
                _messageManager.WriteError(job.task.id, string.IsNullOrEmpty(openError) ? "Registry key not found." : openError, "reg_open_error");
                return Task.CompletedTask;
            }

            using (rk)
            {
                switch (action)
                {
                    case "query":
                        ExecuteQuery(job.task.id, rk, host, hive, subKeyPath);
                        break;
                    case "add":
                        ExecuteAdd(job.task.id, rk, host, hive, subKeyPath, args);
                        break;
                    case "delete":
                        ExecuteDelete(job.task.id, rk, host, hive, subKeyPath, args.keyName ?? string.Empty);
                        break;
                }
            }

            return Task.CompletedTask;
        }

        private static bool TryParseArgs(string parameters, out RegArgs? args, out string action, out string error, out string errorCode)
        {
            args = null;
            action = string.Empty;

            try
            {
                args = WireJson.Deserialize<RegArgs>(parameters);
            }
            catch (Exception e)
            {
                error = $"Failed to parse arguments: {e.Message}";
                errorCode = "invalid_arguments";
                return false;
            }

            if (args is null || string.IsNullOrWhiteSpace(args.keyPath) || string.IsNullOrWhiteSpace(args.action))
            {
                error = "Invalid registry arguments.";
                errorCode = "invalid_arguments";
                return false;
            }

            action = args.action.Trim().ToLowerInvariant();
            if (action is not ("query" or "add" or "delete"))
            {
                error = $"Invalid action: {args.action}";
                errorCode = "invalid_action";
                return false;
            }

            error = string.Empty;
            errorCode = string.Empty;
            return true;
        }

        private (IRegistryKeyAdapter? Key, string Error) OpenKey(
            string host,
            string hive,
            string subKeyPath,
            string normalizedPath,
            bool writable,
            bool createIfMissing)
        {
            if (_customOpener is not null)
            {
                return _customOpener(host, hive, subKeyPath, normalizedPath, writable, createIfMissing);
            }

            if (OperatingSystem.IsWindows())
            {
                return OpenWindowsRegistryKey(host, hive, subKeyPath, normalizedPath, writable, createIfMissing);
            }

            return (null, "Registry operations are only supported on Windows.");
        }

        private void ExecuteQuery(string taskId, IRegistryKeyAdapter rk, string host, string hive, string subKeyPath)
        {
            try
            {
                List<string> subkeys = rk.GetSubKeyNames().ToList();
                string[] valueNames = rk.GetValueNames();
                var values = new List<RegValueOutput>(valueNames.Length);

                foreach (string valueName in valueNames)
                {
                    try
                    {
                        RegValueKind kind = rk.GetValueKind(valueName);
                        object? rawValue = rk.GetValue(valueName);
                        values.Add(new RegValueOutput
                        {
                            Name = valueName,
                            Type = kind.ToString(),
                            Value = FormatRegistryValue(rawValue, kind),
                        });
                    }
                    catch (Exception e)
                    {
                        values.Add(new RegValueOutput
                        {
                            Name = valueName,
                            Type = RegValueKind.Unknown.ToString(),
                            Value = $"<error: {e.Message}>",
                        });
                    }
                }

                string fullKey = string.IsNullOrEmpty(subKeyPath) ? hive : $"{hive}\\{subKeyPath}";
                _messageManager.WriteJson(
                    taskId,
                    new RegQueryOutput
                    {
                        Host = host,
                        Hive = hive,
                        Key = subKeyPath,
                        Subkeys = subkeys,
                        Values = values,
                    },
                    RegJsonContext.Default.RegQueryOutput,
                    MessageManagerExtensions.CreateEventMap("rr", fullKey, host));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(taskId, e.Message, "reg_query_error");
            }
        }

        private void ExecuteAdd(string taskId, IRegistryKeyAdapter rk, string host, string hive, string subKeyPath, RegArgs args)
        {
            string valueName = args.keyName ?? string.Empty;
            string keyType = (args.keyType ?? string.Empty).Trim().ToLowerInvariant();

            if (!TryParseAddValue(keyType, args.keyValue ?? string.Empty, out RegValueKind kind, out object? parsedValue, out string parseError, out string errorCode))
            {
                _messageManager.WriteError(taskId, parseError, errorCode);
                return;
            }

            try
            {
                rk.SetValue(valueName, parsedValue!, kind);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(taskId, e.Message, "reg_add_error");
                return;
            }

            string fullKey = string.IsNullOrEmpty(subKeyPath) ? hive : $"{hive}\\{subKeyPath}";
            string valueLabel = string.IsNullOrEmpty(valueName) ? "(Default)" : valueName;
            _messageManager.WriteJson(
                taskId,
                new RegAddOutput
                {
                    Host = host,
                    Hive = hive,
                    Key = subKeyPath,
                    Name = valueName,
                    Type = keyType,
                    Added = true,
                },
                RegJsonContext.Default.RegAddOutput,
                MessageManagerExtensions.CreateEventMap(
                    "rw",
                    $"{fullKey}\\{valueLabel} ({keyType}) = {args.keyValue ?? string.Empty}",
                    host));
        }

        private void ExecuteDelete(string taskId, IRegistryKeyAdapter rk, string host, string hive, string subKeyPath, string keyName)
        {
            try
            {
                rk.DeleteValue(keyName, true);
                string fullKey = string.IsNullOrEmpty(subKeyPath) ? hive : $"{hive}\\{subKeyPath}";
                _messageManager.WriteJson(
                    taskId,
                    new RegDeleteOutput
                    {
                        Host = host,
                        Hive = hive,
                        Key = subKeyPath,
                        Name = keyName,
                        Deleted = true,
                    },
                    RegJsonContext.Default.RegDeleteOutput,
                    MessageManagerExtensions.CreateEventMap("rd", $"{fullKey}\\{keyName}", host));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(taskId, e.Message, "reg_delete_error");
            }
        }

        private static bool TryParseAddValue(
            string keyType,
            string rawValue,
            out RegValueKind kind,
            out object? value,
            out string error,
            out string errorCode)
        {
            kind = RegValueKind.Unknown;
            value = null;
            error = string.Empty;
            errorCode = string.Empty;

            switch (keyType)
            {
                case "string":
                    kind = RegValueKind.String;
                    value = rawValue;
                    return true;

                case "expand_string":
                    kind = RegValueKind.ExpandString;
                    value = rawValue;
                    return true;

                case "dword":
                    if (!TryParseDWord(rawValue, out int dwordVal))
                    {
                        error = $"Invalid DWORD value: '{rawValue}'.";
                        errorCode = "reg_add_error";
                        return false;
                    }
                    kind = RegValueKind.DWord;
                    value = dwordVal;
                    return true;

                case "qword":
                    if (!TryParseQWord(rawValue, out long qwordVal))
                    {
                        error = $"Invalid QWORD value: '{rawValue}'.";
                        errorCode = "reg_add_error";
                        return false;
                    }
                    kind = RegValueKind.QWord;
                    value = qwordVal;
                    return true;

                case "binary":
                    if (rawValue.Length == 0)
                    {
                        kind = RegValueKind.Binary;
                        value = Array.Empty<byte>();
                        return true;
                    }
                    try
                    {
                        kind = RegValueKind.Binary;
                        value = Convert.FromBase64String(rawValue);
                        return true;
                    }
                    catch (FormatException)
                    {
                        error = "Invalid base64 binary value.";
                        errorCode = "reg_add_error";
                        return false;
                    }

                case "multi_string":
                    kind = RegValueKind.MultiString;
                    value = rawValue.Length == 0 ? Array.Empty<string>() : rawValue.Split(',');
                    return true;

                default:
                    error = "Invalid key type selected.";
                    errorCode = "invalid_key_type";
                    return false;
            }
        }

        private static bool TryParseDWord(string rawValue, out int result)
        {
            ReadOnlySpan<char> span = rawValue.AsSpan().Trim();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (uint.TryParse(span[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hexVal))
                {
                    result = unchecked((int)hexVal);
                    return true;
                }

                result = 0;
                return false;
            }

            if (int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }

            if (uint.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint unsignedVal))
            {
                result = unchecked((int)unsignedVal);
                return true;
            }

            return false;
        }

        private static bool TryParseQWord(string rawValue, out long result)
        {
            ReadOnlySpan<char> span = rawValue.AsSpan().Trim();
            if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (ulong.TryParse(span[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong hexVal))
                {
                    result = unchecked((long)hexVal);
                    return true;
                }

                result = 0;
                return false;
            }

            if (long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }

            if (ulong.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong unsignedVal))
            {
                result = unchecked((long)unsignedVal);
                return true;
            }

            return false;
        }

        private static void ParseKeyPath(string keyPath, out string hive, out string subKeyPath, out string normalizedPath)
        {
            string[] parts = keyPath.Trim().Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                hive = string.Empty;
                subKeyPath = string.Empty;
                normalizedPath = string.Empty;
                return;
            }

            string rawHive = parts[0].Trim();
            hive = HiveAliases.TryGetValue(rawHive, out string? canonicalHive)
                ? canonicalHive
                : rawHive.ToUpperInvariant();

            subKeyPath = parts.Length > 1 ? string.Join('\\', parts, 1, parts.Length - 1) : string.Empty;
            normalizedPath = subKeyPath.Length > 0 ? $"{hive}\\{subKeyPath}" : hive;
        }

        [SupportedOSPlatform("windows")]
        private static bool TryGetWindowsHive(string hive, out RegistryHive regHive, out bool supportsRemote)
        {
            switch (hive)
            {
                case "HKLM":
                    regHive = RegistryHive.LocalMachine;
                    supportsRemote = true;
                    return true;
                case "HKCU":
                    regHive = RegistryHive.CurrentUser;
                    supportsRemote = false;
                    return true;
                case "HKU":
                    regHive = RegistryHive.Users;
                    supportsRemote = true;
                    return true;
                case "HKCC":
                    regHive = RegistryHive.CurrentConfig;
                    supportsRemote = false;
                    return true;
                case "HKCR":
                    regHive = RegistryHive.ClassesRoot;
                    supportsRemote = false;
                    return true;
                default:
                    regHive = default;
                    supportsRemote = false;
                    return false;
            }
        }

        [SupportedOSPlatform("windows")]
        private static (IRegistryKeyAdapter? Key, string Error) OpenWindowsRegistryKey(
            string hostname,
            string hive,
            string subKeyPath,
            string fullKeyPath,
            bool writable,
            bool createIfMissing)
        {
            if (!TryGetWindowsHive(hive, out RegistryHive regHive, out bool supportsRemote))
            {
                return (null, "Invalid hive selected.");
            }

            bool isRemote = !string.IsNullOrEmpty(hostname);
            if (isRemote && !supportsRemote)
            {
                return (null, $"Hive '{hive}' cannot be accessed remotely. Only HKLM and HKU are supported.");
            }

            RegistryKey? baseKey = null;
            try
            {
                baseKey = isRemote
                    ? RegistryKey.OpenRemoteBaseKey(regHive, hostname)
                    : RegistryKey.OpenBaseKey(regHive, RegistryView.Default);

                if (string.IsNullOrEmpty(subKeyPath))
                {
                    return (new WindowsRegistryKeyAdapter(baseKey, baseKey), string.Empty);
                }

                RegistryKey? subKey = createIfMissing
                    ? baseKey.CreateSubKey(subKeyPath)
                    : baseKey.OpenSubKey(subKeyPath, writable);

                if (subKey is null)
                {
                    baseKey.Dispose();
                    return (null, $"Registry key '{fullKeyPath}' not found.");
                }

                return (new WindowsRegistryKeyAdapter(baseKey, subKey), string.Empty);
            }
            catch (Exception e)
            {
                baseKey?.Dispose();
                return (null, e.Message);
            }
        }

        private static string FormatRegistryValue(object? rawValue, RegValueKind kind)
        {
            if (rawValue is null)
            {
                return string.Empty;
            }

            if (kind == RegValueKind.Binary && rawValue is byte[] bytes)
            {
                return BitConverter.ToString(bytes).Replace('-', ' ');
            }

            if (rawValue is string[] multiString)
            {
                return string.Join(", ", multiString);
            }

            return rawValue.ToString() ?? string.Empty;
        }
    }
}
