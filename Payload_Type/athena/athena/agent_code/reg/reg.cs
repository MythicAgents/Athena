using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using Microsoft.Win32;
using reg;
using System.Runtime.Versioning;
using System.Text;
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

    [SupportedOSPlatform("windows")]
    internal sealed class WindowsRegistryKeyAdapter : IRegistryKeyAdapter
    {
        private readonly RegistryKey? _remoteBaseKey;
        private readonly RegistryKey _key;

        public WindowsRegistryKeyAdapter(RegistryKey? remoteBaseKey, RegistryKey key)
        {
            _remoteBaseKey = remoteBaseKey;
            _key = key;
        }

        public string[] GetSubKeyNames() => _key.GetSubKeyNames();
        public string[] GetValueNames() => _key.GetValueNames();
        public RegValueKind GetValueKind(string name) => FromWin32(_key.GetValueKind(name));
        public object? GetValue(string name) => _key.GetValue(name);
        public void SetValue(string name, object value, RegValueKind valueKind) => _key.SetValue(name, value, ToWin32(valueKind));
        public void DeleteValue(string name, bool throwOnMissingValue) => _key.DeleteValue(name, throwOnMissingValue);

        public void Dispose()
        {
            _key.Dispose();
            _remoteBaseKey?.Dispose();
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
        };

        public string Name => "reg";
        private readonly Func<string, string, string, string, bool, bool, (IRegistryKeyAdapter? Key, string Error)>? _customOpener;
        private IAgentConfig? config { get; set; }
        private IMessageManager messageManager { get; set; }
        private ILogger? logger { get; set; }
        private ITokenManager? tokenManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.config = config;
            this.logger = logger;
            this.tokenManager = tokenManager;
        }

        internal Plugin(
            IMessageManager messageManager,
            Func<string, string, string, string, bool, bool, (IRegistryKeyAdapter? Key, string Error)> customOpener)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(customOpener);
            this.messageManager = messageManager;
            this._customOpener = customOpener;
        }

        public Task Execute(ServerJob job)
        {
            if (_customOpener is null && !OperatingSystem.IsWindows())
            {
                messageManager.WriteError(job.task.id, "Registry operations are only supported on Windows.", "unsupported_platform");
                return Task.CompletedTask;
            }

            RegArgs? args;
            try
            {
                args = WireJson.Deserialize<RegArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null || string.IsNullOrEmpty(args.keyPath) || string.IsNullOrEmpty(args.action))
            {
                messageManager.WriteError(job.task.id, "Invalid registry arguments.", "invalid_arguments");
                return Task.CompletedTask;
            }

            string action = args.action.ToLowerInvariant();
            if (action is not ("query" or "add" or "delete"))
            {
                messageManager.WriteError(job.task.id, $"Invalid action: {args.action}", "invalid_action");
                return Task.CompletedTask;
            }

            bool createIfMissing = action == "add";
            bool writable = action == "add" || action == "delete";

            string normalizedPath = NormalizeKey(args.keyPath);
            SplitHiveAndSubKey(normalizedPath, out string hive, out string subKeyPath);
            string host = args.hostName ?? string.Empty;

            IRegistryKeyAdapter? rk = null;
            string openError = string.Empty;
            if (_customOpener is not null)
            {
                (rk, openError) = _customOpener(host, hive, subKeyPath, normalizedPath, writable, createIfMissing);
            }
            else if (OperatingSystem.IsWindows())
            {
                if (TryGetRegistryKey(host, hive, subKeyPath, normalizedPath, writable, createIfMissing, out RegistryKey? baseKey, out RegistryKey? winKey, out openError) && winKey is not null)
                {
                    rk = new WindowsRegistryKeyAdapter(baseKey, winKey);
                }
                else
                {
                    baseKey?.Dispose();
                }
            }

            if (rk is null)
            {
                messageManager.WriteError(job.task.id, string.IsNullOrEmpty(openError) ? "Registry key not found." : openError, "reg_open_error");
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

        private void ExecuteQuery(string taskId, IRegistryKeyAdapter rk, string host, string hive, string subKeyPath)
        {
            try
            {
                List<string> subkeys = rk.GetSubKeyNames().ToList();
                string[] valueNames = rk.GetValueNames();
                var values = new List<RegValueOutput>(valueNames.Length);

                foreach (string valueName in valueNames)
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

                messageManager.WriteJson(
                    taskId,
                    new RegQueryOutput
                    {
                        Action = "query",
                        Host = host,
                        Hive = hive,
                        Key = subKeyPath,
                        Subkeys = subkeys,
                        Values = values,
                    },
                    RegJsonContext.Default.RegQueryOutput);
            }
            catch (Exception e)
            {
                messageManager.WriteError(taskId, e.Message, "reg_query_error");
            }
        }

        private void ExecuteAdd(string taskId, IRegistryKeyAdapter rk, string host, string hive, string subKeyPath, RegArgs args)
        {
            string valueName = args.keyName ?? string.Empty;
            string keyType = (args.keyType ?? string.Empty).ToLowerInvariant();
            bool ok;
            string errorMessage;

            switch (keyType)
            {
                case "string":
                    ok = TryAddRegKey(rk, valueName, args.keyValue ?? string.Empty, RegValueKind.String, out errorMessage);
                    break;
                case "dword":
                    ok = TryAddRegKey(rk, valueName, args.keyValue ?? string.Empty, RegValueKind.DWord, out errorMessage);
                    break;
                case "qword":
                    ok = TryAddRegKey(rk, valueName, args.keyValue ?? string.Empty, RegValueKind.QWord, out errorMessage);
                    break;
                case "binary":
                    ok = TryAddRegKey(rk, valueName, Misc.Base64DecodeToByteArray(args.keyValue ?? string.Empty), RegValueKind.Binary, out errorMessage);
                    break;
                case "multi_string":
                    ok = TryAddRegKey(rk, valueName, (args.keyValue ?? string.Empty).Split(','), RegValueKind.MultiString, out errorMessage);
                    break;
                case "expand_string":
                    ok = TryAddRegKey(rk, valueName, args.keyValue ?? string.Empty, RegValueKind.ExpandString, out errorMessage);
                    break;
                default:
                    messageManager.WriteError(taskId, "Invalid key type selected.", "invalid_key_type");
                    return;
            }

            if (!ok)
            {
                messageManager.WriteError(taskId, errorMessage, "reg_add_error");
                return;
            }

            messageManager.WriteJson(
                taskId,
                new RegAddOutput
                {
                    Action = "add",
                    Host = host,
                    Hive = hive,
                    Key = subKeyPath,
                    Name = valueName,
                    Type = keyType,
                    Added = true,
                },
                RegJsonContext.Default.RegAddOutput);
        }

        private void ExecuteDelete(string taskId, IRegistryKeyAdapter rk, string host, string hive, string subKeyPath, string keyName)
        {
            try
            {
                rk.DeleteValue(keyName, true);
                messageManager.WriteJson(
                    taskId,
                    new RegDeleteOutput
                    {
                        Action = "delete",
                        Host = host,
                        Hive = hive,
                        Key = subKeyPath,
                        Name = keyName,
                        Deleted = true,
                    },
                    RegJsonContext.Default.RegDeleteOutput);
            }
            catch (Exception e)
            {
                messageManager.WriteError(taskId, e.Message, "reg_delete_error");
            }
        }

        private static bool TryAddRegKey<T>(IRegistryKeyAdapter rk, string keyName, T keyValue, RegValueKind valueType, out string errorMessage) where T : notnull
        {
            try
            {
                rk.SetValue(keyName, keyValue, valueType);
                errorMessage = string.Empty;
                return true;
            }
            catch (Exception e)
            {
                errorMessage = e.Message;
                return false;
            }
        }

        private static string NormalizeKey(string text)
        {
            int separatorIndex = text.IndexOf('\\');
            string hive = separatorIndex >= 0 ? text[..separatorIndex] : text;
            if (HiveAliases.TryGetValue(hive, out string? mapped))
            {
                return separatorIndex >= 0 ? mapped + text[separatorIndex..] : mapped;
            }

            return text;
        }

        private static void SplitHiveAndSubKey(string normalizedPath, out string hive, out string subKeyPath)
        {
            string[] regParts = normalizedPath.Split('\\');
            hive = regParts[0].ToUpperInvariant();
            subKeyPath = regParts.Length > 1 ? string.Join('\\', regParts, 1, regParts.Length - 1) : string.Empty;
        }

        [SupportedOSPlatform("windows")]
        private static bool TryGetRegistryKey(string hostname, string hive, string path, string fullKeyPath, bool writable, bool createIfMissing, out RegistryKey? remoteBaseKey, out RegistryKey? rk, out string err)
        {
            remoteBaseKey = null;
            rk = null;
            try
            {
                RegistryKey? root;
                if (string.IsNullOrEmpty(hostname))
                {
                    root = hive switch
                    {
                        "HKCU" => Registry.CurrentUser,
                        "HKU" => Registry.Users,
                        "HKCC" => Registry.CurrentConfig,
                        "HKLM" => Registry.LocalMachine,
                        _ => null
                    };
                }
                else
                {
                    RegistryHive? regHive = hive switch
                    {
                        "HKCU" => RegistryHive.CurrentUser,
                        "HKU" => RegistryHive.Users,
                        "HKCC" => RegistryHive.CurrentConfig,
                        "HKLM" => RegistryHive.LocalMachine,
                        _ => null
                    };
                    if (regHive is null)
                    {
                        err = "Invalid hive selected.";
                        return false;
                    }
                    remoteBaseKey = RegistryKey.OpenRemoteBaseKey(regHive.Value, hostname);
                    root = remoteBaseKey;
                }

                if (root is null)
                {
                    err = "Invalid hive selected.";
                    return false;
                }

                rk = createIfMissing ? root.CreateSubKey(path) : root.OpenSubKey(path, writable);
                if (rk is null)
                {
                    err = $"Registry key '{fullKeyPath}' not found.";
                    return false;
                }

                err = string.Empty;
                return true;
            }
            catch (Exception e)
            {
                remoteBaseKey?.Dispose();
                remoteBaseKey = null;
                rk = null;
                err = e.Message;
                return false;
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
                return PrintByteArray(bytes);
            }

            if (rawValue is string[] multiString)
            {
                return string.Join(", ", multiString);
            }

            return rawValue.ToString() ?? string.Empty;
        }

        private static string PrintByteArray(byte[] bytes)
        {
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(bytes.Length * 3);
            for (int i = 0; i < bytes.Length; ++i)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }
                sb.AppendFormat("{0:X2}", bytes[i]);
            }
            return sb.ToString();
        }
    }
}
