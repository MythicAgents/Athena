using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using Microsoft.Win32;
using reg;
using System.Text;
using System.Text.Json;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "reg";
        private IAgentConfig config { get; set; }
        private IMessageManager messageManager { get; set; }
        private ILogger logger { get; set; }
        private ITokenManager tokenManager { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.config = config;
            this.logger = logger;
            this.tokenManager = tokenManager;
        }
        public Task Execute(ServerJob job)
        {
            RegArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<RegArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    status = "error",
                    completed = true,
                    user_output = $"Failed to parse arguments: {e.Message}"
                });
                return Task.CompletedTask;
            }

            TaskResponse rr = new TaskResponse()
            {
                task_id = job.task.id,
            };

            if (args is null || string.IsNullOrEmpty(args.keyPath) || string.IsNullOrEmpty(args.action))
            {
                rr.status = "error";
                rr.completed = true;
                rr.user_output = "Invalid registry arguments.";
                this.messageManager.AddTaskResponse(rr);
                return Task.CompletedTask;
            }

            string action = args.action.ToLowerInvariant();
            bool createIfMissing = action == "add";
            bool writable = action == "add" || action == "delete";

            args.keyPath = NormalizeKey(args.keyPath);
            if (!TryGetRegistryKey(args.hostName, args.keyPath, writable, createIfMissing, out RegistryKey? baseKey, out RegistryKey? rk, out string response) || rk is null)
            {
                baseKey?.Dispose();
                rr.status = "error";
                rr.completed = true;
                rr.user_output = string.IsNullOrEmpty(response) ? "Registry key not found." : response;
                this.messageManager.AddTaskResponse(rr);
                return Task.CompletedTask;
            }

            using (baseKey)
            using (rk)
            {
                switch (action)
                {
                    case "query":
                        if (!TryQueryRegKey(rk, args.keyPath, out response))
                        {
                            rr.status = "error";
                        }
                        rr.user_output = response;
                        rr.completed = true;
                        break;
                    case "add":
                        bool ok = false;
                        switch (args.keyType?.ToLowerInvariant())
                        {
                            case "string":
                                ok = TryAddRegKey(rk, args.keyName, args.keyValue, RegistryValueKind.String, out response);
                                break;
                            case "dword":
                                ok = TryAddRegKey(rk, args.keyName, args.keyValue, RegistryValueKind.DWord, out response);
                                break;
                            case "qword":
                                ok = TryAddRegKey(rk, args.keyName, args.keyValue, RegistryValueKind.QWord, out response);
                                break;
                            case "binary":
                                ok = TryAddRegKey(rk, args.keyName, Misc.Base64DecodeToByteArray(args.keyValue), RegistryValueKind.Binary, out response);
                                break;
                            case "multi_string":
                                ok = TryAddRegKey(rk, args.keyName, (args.keyValue ?? string.Empty).Split(','), RegistryValueKind.MultiString, out response);
                                break;
                            case "expand_string":
                                ok = TryAddRegKey(rk, args.keyName, args.keyValue, RegistryValueKind.ExpandString, out response);
                                break;
                            default:
                                ok = false;
                                response = "Invalid key type selected.";
                                break;
                        }
                        if (!ok)
                        {
                            rr.status = "error";
                        }
                        rr.user_output = response;
                        rr.completed = true;
                        break;
                    case "delete":
                        if (!TryDeleteRegKey(rk, args.keyPath, args.keyName, out response))
                        {
                            rr.status = "error";
                        }
                        rr.user_output = response;
                        rr.completed = true;
                        break;
                    default:
                        rr.status = "error";
                        rr.user_output = $"Invalid action: {args.action}";
                        rr.completed = true;
                        break;
                }
            }

            messageManager.AddTaskResponse(rr);
            return Task.CompletedTask;
        }
        private bool TryDeleteRegKey(RegistryKey rk, string keyPath, string keyName, out string message)
        {
            try
            {
                if (rk is null)
                {
                    message = "Key not found.";
                    return false;
                }

                rk.DeleteValue(keyName, true);
                message = "Success.";
                return true;
            }
            catch (Exception e)
            {
                message = e.ToString();
                return false;
            }
        }
        private bool TryQueryRegKey(RegistryKey rk, string keyPath, out string message)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendFormat("Main Key: {0}", rk).AppendLine();
                foreach (var Subkey in rk.GetValueNames()) // var = type ambiguous
                {
                    if (rk.GetValueKind(Subkey).ToString().ToLower() == "binary")
                    {
                        var value = (byte[])rk.GetValue(Subkey);
                        sb.AppendFormat("{0} - {1} - {2}", Subkey, rk.GetValueKind(Subkey), PrintByteArray(value)).AppendLine();
                    }
                    else
                    {
                        sb.AppendFormat("{0} - {1} - {2}", Subkey, rk.GetValueKind(Subkey), rk.GetValue(Subkey)).AppendLine();

                    }

                }

                message = sb.ToString();
                return true;
            }
            catch (Exception e)
            {
                message = e.ToString();
                return false;
            }
        }
        private bool TryAddRegKey<T>(RegistryKey rk, string keyName, T keyValue, RegistryValueKind valueType, out string message)
        {
            try
            {
                if (string.IsNullOrEmpty(keyName))
                {
                    keyName = "";
                }
                rk.SetValue(keyName, keyValue, valueType);
                message = "Added.";
                return true;
            }
            catch (Exception e)
            {
                message = e.ToString();
                return false;
            }
        }
        private string NormalizeKey(string text)
        {
            Dictionary<string, string> dic = new Dictionary<string, string>()
            {
                {"HKEY_LOCAL_MACHINE","HKLM" },
                {"HKEY_CURRENT_USER", "HKCU" },
                {"HKEY_USERS", "HKU" },
                {"HKEY_CURRENT_CONFIG", "HKCC" },

            };

            string hive = text.Split("\\")[0];

            if (dic.ContainsKey(hive))
            {
                text = text.Replace(hive, dic[hive]);
            }

            return text;
        }
        private bool TryGetRegistryKey(string hostname, string keyPath, bool writable, bool createIfMissing, out RegistryKey? remoteBaseKey, out RegistryKey? rk, out string err)
        {
            remoteBaseKey = null;
            rk = null;
            string[] regParts = keyPath.Split('\\');
            string hive = regParts[0].ToUpperInvariant();
            string path = regParts.Length > 1 ? string.Join('\\', regParts, 1, regParts.Length - 1) : string.Empty;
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
                    err = $"Registry key '{keyPath}' not found.";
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
                err = e.ToString();
                return false;
            }
        }
        private string PrintByteArray(byte[] Bytes)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < Bytes.Length; ++i)
            {
                sb.Append(string.Format("{0:X2}" + " ", Bytes[i]));
            }
            return sb.ToString();
        }
    }
}
