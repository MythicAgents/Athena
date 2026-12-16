using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using nslookup;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "nslookup";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }
        public async Task Execute(ServerJob job)
        {
            NsLookupArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<NsLookupArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = $"Failed to parse parameters: {ex.Message}",
                    task_id = job.task.id,
                    status = "error",
                });
                return;
            }

            if (args is null)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = "Invalid parameters.",
                    task_id = job.task.id,
                    status = "error",
                });
                return;
            }

            if (!args.Validate(out var message))
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = message,
                    task_id = job.task.id,
                    status = "error",
                });
                return;
            }

            IEnumerable<string> hosts;
            try
            {
                if (!string.IsNullOrEmpty(args.targetlist))
                {
                    hosts = GetTargetsFromFile(Misc.Base64DecodeToByteArray(args.targetlist));
                }
                else
                {
                    hosts = args.hosts.Split(',', StringSplitOptions.RemoveEmptyEntries);
                }
            }
            catch (Exception ex)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    completed = true,
                    user_output = $"Failed to parse target list: {ex.Message}",
                    task_id = job.task.id,
                    status = "error",
                });
                return;
            }

            StringBuilder sb = new StringBuilder();
            foreach (var rawHost in hosts)
            {
                string host = rawHost.Trim();
                if (string.IsNullOrEmpty(host))
                {
                    continue;
                }

                try
                {
                    if (IPAddress.TryParse(host, out IPAddress? ipAddy))
                    {
                        sb.AppendLine(ReverseLookup(ipAddy));
                    }
                    else
                    {
                        sb.AppendLine(LookUpByHost(host));
                    }
                }
                catch
                {
                    sb.AppendLine($"{host}\t\tNOTFOUND");
                }
            }

            messageManager.AddTaskResponse(new TaskResponse
            {
                completed = true,
                user_output = sb.ToString(),
                task_id = job.task.id,
            });
        }
        private IEnumerable<string> GetTargetsFromFile(byte[] b)
        {
            string allData = Misc.GetEncoding(b).GetString(b);

            return allData.Split(Environment.NewLine);
        }

        private string ReverseLookup(IPAddress ip)
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                IPHostEntry hostInfo = Dns.GetHostEntry(ip);

                if (!string.IsNullOrEmpty(hostInfo.HostName))
                {
                    sb.AppendLine($"{ip}\t\t{hostInfo.HostName}");
                }

                foreach (var alias in hostInfo.Aliases)
                {
                    if (!string.IsNullOrEmpty(alias) &&
                        !string.Equals(alias, hostInfo.HostName, StringComparison.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"{ip}\t\t{alias}");
                    }
                }

                if (sb.Length == 0)
                {
                    sb.AppendLine($"{ip}\t\tNOTFOUND");
                }
            }
            catch
            {
                sb.AppendLine($"{ip}\t\tNOTFOUND");
            }

            return sb.ToString();
        }

        private string LookUpByHost(string host)
        {
            StringBuilder sb = new StringBuilder(); 
            try
            {
                foreach (var ip in Dns.GetHostEntry(host).AddressList)
                {
                    sb.AppendLine(String.Format($"{host}\t\t{ip}"));
                }
            }
            catch
            {
                sb.AppendLine(String.Format($"{host}\t\tNOTFOUND"));
            }

            return sb.ToString();
        }
    }
}
