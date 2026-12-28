using System.Net;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using nslookup;

namespace Agent
{
    internal sealed class NsLookupResultOutput
    {
        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        [JsonPropertyName("lookup_type")]
        public string LookupType { get; set; } = string.Empty;

        [JsonPropertyName("host_name")]
        public string HostName { get; set; } = string.Empty;

        [JsonPropertyName("addresses")]
        public List<string> Addresses { get; set; } = new();

        [JsonPropertyName("aliases")]
        public List<string> Aliases { get; set; } = new();

        [JsonPropertyName("found")]
        public bool Found { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<NsLookupResultOutput>))]
    internal partial class NsLookupJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "nslookup";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            NsLookupArgs? args;
            try
            {
                args = WireJson.Deserialize<NsLookupArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse parameters: {ex.Message}", "invalid_parameters");
                return Task.CompletedTask;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_parameters");
                return Task.CompletedTask;
            }

            if (!args.Validate(out var message))
            {
                messageManager.WriteError(job.task.id, message, "invalid_parameters");
                return Task.CompletedTask;
            }

            IEnumerable<string> hosts;
            try
            {
                if (!string.IsNullOrEmpty(args.targetlist))
                {
                    hosts = GetTargetsFromFile(Convert.FromBase64String(args.targetlist));
                }
                else
                {
                    hosts = args.hosts.Split(',', StringSplitOptions.RemoveEmptyEntries);
                }
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse target list: {ex.Message}", "invalid_targetlist");
                return Task.CompletedTask;
            }

            var results = new List<NsLookupResultOutput>();
            foreach (var rawHost in hosts)
            {
                string host = rawHost.Trim();
                if (string.IsNullOrEmpty(host))
                {
                    continue;
                }

                results.Add(IPAddress.TryParse(host, out IPAddress? ipAddy)
                    ? ReverseLookup(host, ipAddy)
                    : LookUpByHost(host));
            }

            messageManager.WriteJson(
                job.task.id,
                results,
                NsLookupJsonContext.Default.ListNsLookupResultOutput,
                BuildLookupEvents(results));
            return Task.CompletedTask;
        }

        private static Dictionary<string, string>? BuildLookupEvents(List<NsLookupResultOutput> results)
        {
            if (results.Count == 0)
            {
                return null;
            }

            if (results.Count == 1)
            {
                NsLookupResultOutput single = results[0];
                return MessageManagerExtensions.CreateEventMap("nc", $"DNS {single.LookupType} lookup {single.Query}");
            }

            string[] queries = results.Select(r => r.Query).ToArray();
            string preview = MessageManagerExtensions.FormatItemPreview(queries);
            return MessageManagerExtensions.CreateEventMap("nc", $"DNS lookup for {results.Count} targets ({preview})");
        }

        private static IEnumerable<string> GetTargetsFromFile(byte[] b)
        {
            string allData = Misc.GetEncoding(b).GetString(b);
            return allData.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static NsLookupResultOutput ReverseLookup(string query, IPAddress ip)
        {
            var result = new NsLookupResultOutput
            {
                Query = query,
                LookupType = "reverse",
            };

            try
            {
                IPHostEntry hostInfo = Dns.GetHostEntry(ip);
                result.HostName = hostInfo.HostName ?? string.Empty;
                result.Addresses = hostInfo.AddressList
                    .Select(a => a.ToString())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (result.Addresses.Count == 0)
                {
                    result.Addresses.Add(ip.ToString());
                }

                result.Aliases = hostInfo.Aliases
                    .Where(alias => !string.IsNullOrEmpty(alias) &&
                        !string.Equals(alias, result.HostName, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                result.Found = !string.IsNullOrEmpty(result.HostName) || result.Aliases.Count > 0;
                if (!result.Found)
                {
                    result.Error = "Not found";
                }
            }
            catch (Exception ex)
            {
                result.Addresses.Add(ip.ToString());
                result.Found = false;
                result.Error = ex.Message;
            }

            return result;
        }

        private static NsLookupResultOutput LookUpByHost(string host)
        {
            var result = new NsLookupResultOutput
            {
                Query = host,
                LookupType = "forward",
            };

            try
            {
                IPHostEntry hostInfo = Dns.GetHostEntry(host);
                result.HostName = hostInfo.HostName ?? string.Empty;
                result.Addresses = hostInfo.AddressList
                    .Select(ip => ip.ToString())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                result.Aliases = hostInfo.Aliases
                    .Where(alias => !string.IsNullOrEmpty(alias))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                result.Found = result.Addresses.Count > 0;
                if (!result.Found)
                {
                    result.Error = "Not found";
                }
            }
            catch (Exception ex)
            {
                result.Found = false;
                result.Error = ex.Message;
            }

            return result;
        }
    }
}
