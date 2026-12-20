using Agent.Interfaces;
using Agent.Models;
using System.Collections;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class LdapEntryOutput
    {
        [JsonPropertyName("distinguished_name")]
        public string DistinguishedName { get; set; } = string.Empty;

        [JsonPropertyName("attributes")]
        public Dictionary<string, List<string>> Attributes { get; set; } = new();
    }

    internal sealed class LdapActionOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("domain")]
        public string Domain { get; set; } = string.Empty;

        [JsonPropertyName("connected")]
        public bool Connected { get; set; }

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(List<LdapEntryOutput>))]
    [JsonSerializable(typeof(LdapActionOutput))]
    internal partial class LdapJsonContext : JsonSerializerContext
    {
    }

    internal interface ILdapSession : IDisposable
    {
        void Bind();
        object Search(SearchRequest request);
    }

    internal sealed class LdapConnectionSession : ILdapSession
    {
        private readonly LdapConnection _connection;

        public LdapConnectionSession(LdapDirectoryIdentifier identifier, NetworkCredential? credential)
        {
            _connection = credential is null
                ? new LdapConnection(identifier)
                : new LdapConnection(identifier, credential);
        }

        public void Bind() => _connection.Bind();

        public object Search(SearchRequest request)
        {
            SearchResponse response = (SearchResponse)_connection.SendRequest(request);
            return response.Entries;
        }

        public void Dispose() => _connection.Dispose();
    }

    public class Plugin : IPlugin, IDisposable
    {
        private const string AllPropertiesKeyword = "all";
        private const string DefaultFilter = "(objectCategory=*)";
        private static readonly TimeSpan DefaultSearchTimeLimit = TimeSpan.FromSeconds(120);

        private static readonly Dictionary<string, string> CategoryFilters = new(StringComparer.OrdinalIgnoreCase)
        {
            ["user"] = "(samAccountType=805306368)",
            ["group"] = "(|(samAccountType=268435456)(samAccountType=268435457)(samAccountType=536870912)(samAccountType=536870913))",
            ["ou"] = "(objectCategory=organizationalUnit)",
            ["computer"] = "(samAccountType=805306369)",
            ["*"] = DefaultFilter,
            ["trust"] = "(samAccountType=805306370)",
        };

        private readonly object _sessionLock = new();
        private readonly Func<LdapDirectoryIdentifier, NetworkCredential?, ILdapSession> _sessionFactory;
        private ILdapSession? ldapSession;
        private string domain = string.Empty;

        public string Name => "ldap";
        private IMessageManager messageManager { get; }
        private ITokenManager? tokenManager { get; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, (identifier, credential) => new LdapConnectionSession(identifier, credential))
        {
            this.tokenManager = tokenManager;
        }

        internal Plugin(IMessageManager messageManager, Func<LdapDirectoryIdentifier, NetworkCredential?, ILdapSession> sessionFactory)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(sessionFactory);
            this.messageManager = messageManager;
            this._sessionFactory = sessionFactory;
        }

        public Task Execute(ServerJob job)
        {
            LdapArgs? args;
            try
            {
                args = WireJson.Deserialize<LdapArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null || string.IsNullOrEmpty(args.action))
            {
                messageManager.WriteError(job.task.id, "Invalid parameters specified.", "invalid_arguments");
                return Task.CompletedTask;
            }

            switch (args.action.ToLowerInvariant())
            {
                case "query":
                    Query(args, job.task.id);
                    break;
                case "connect":
                    Connect(args, job.task.id);
                    break;
                case "disconnect":
                    Disconnect(job.task.id);
                    break;
                case "set":
                    Set(job.task.id);
                    break;
                default:
                    messageManager.WriteError(job.task.id, "No valid command specified", "invalid_action");
                    break;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
            lock (_sessionLock)
            {
                ldapSession?.Dispose();
                ldapSession = null;
                domain = string.Empty;
            }
        }

        internal static string GetBaseDN(string domain)
        {
            string[] domainComponents = domain.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return string.Join(",", domainComponents.Select(component => $"DC={component}"));
        }

        internal static string[]? ParseProperties(string? rawProperties)
        {
            if (string.IsNullOrWhiteSpace(rawProperties))
            {
                return null;
            }

            string trimmed = rawProperties.Trim();
            if (string.Equals(trimmed, AllPropertiesKeyword, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string[] parsed = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parsed.Length == 0 ? null : parsed;
        }

        internal static string ConstructLdapFilter(LdapArgs args)
        {
            string categoryFilter = string.Empty;
            if (!string.IsNullOrWhiteSpace(args.objectcategory) &&
                CategoryFilters.TryGetValue(args.objectcategory.Trim(), out string? mapped))
            {
                categoryFilter = mapped;
            }

            string customFilter = args.ldapfilter?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(customFilter))
            {
                return string.IsNullOrEmpty(categoryFilter) ? DefaultFilter : categoryFilter;
            }

            return string.IsNullOrEmpty(categoryFilter) ? customFilter : $"(&{categoryFilter}{customFilter})";
        }

        private void Set(string taskId)
        {
            messageManager.WriteError(taskId, "Not implemented yet!", "not_implemented");
        }

        private void Connect(LdapArgs args, string taskId)
        {
            if (!TryGetDomain(args, out string resolvedDomain))
            {
                messageManager.WriteError(taskId, "Failed to identify domain, please specify using the domain switch", "missing_domain");
                return;
            }

            lock (_sessionLock)
            {
                ILdapSession? newSession = null;
                try
                {
                    LdapDirectoryIdentifier directoryIdentifier = GetLdapDirectoryIdentifier(args, resolvedDomain);
                    NetworkCredential? credential = CreateCredential(args, resolvedDomain);
                    newSession = _sessionFactory(directoryIdentifier, credential);
                    newSession.Bind();

                    ldapSession?.Dispose();
                    ldapSession = newSession;
                    domain = resolvedDomain;

                    messageManager.WriteJson(
                        taskId,
                        new LdapActionOutput
                        {
                            Action = "connect",
                            Domain = domain,
                            Connected = true,
                            Message = $"Successfully bound to LDAP at {domain}",
                        },
                        LdapJsonContext.Default.LdapActionOutput);
                }
                catch (Exception e)
                {
                    newSession?.Dispose();
                    messageManager.WriteError(taskId, e.Message, "ldap_bind_error");
                }
            }
        }

        private static bool TryGetDomain(LdapArgs args, out string resolvedDomain)
        {
            if (!string.IsNullOrEmpty(args.domain))
            {
                resolvedDomain = args.domain;
                return true;
            }

            resolvedDomain = ResolveDefaultDomain();
            return !string.IsNullOrEmpty(resolvedDomain);
        }

        private static string ResolveDefaultDomain()
        {
            if (OperatingSystem.IsWindows())
            {
                return Environment.GetEnvironmentVariable("USERDNSDOMAIN") ?? string.Empty;
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return Environment.GetEnvironmentVariable("DOMAIN") ?? string.Empty;
            }

            return string.Empty;
        }

        private static NetworkCredential? CreateCredential(LdapArgs args, string targetDomain)
        {
            if (!string.IsNullOrEmpty(args.username) && !string.IsNullOrEmpty(args.password))
            {
                return new NetworkCredential(args.username, args.password, targetDomain);
            }

            return null;
        }

        private static LdapDirectoryIdentifier GetLdapDirectoryIdentifier(LdapArgs args, string targetDomain)
        {
            string target = string.IsNullOrEmpty(args.server) ? targetDomain : args.server;
            return new LdapDirectoryIdentifier(target);
        }

        private void Disconnect(string taskId)
        {
            lock (_sessionLock)
            {
                if (ldapSession is null)
                {
                    messageManager.WriteJson(
                        taskId,
                        new LdapActionOutput
                        {
                            Action = "disconnect",
                            Domain = string.Empty,
                            Connected = false,
                            Message = "No active LDAP connection.",
                        },
                        LdapJsonContext.Default.LdapActionOutput);
                    return;
                }

                string previousDomain = domain;
                ldapSession.Dispose();
                ldapSession = null;
                domain = string.Empty;
                messageManager.WriteJson(
                    taskId,
                    new LdapActionOutput
                    {
                        Action = "disconnect",
                        Domain = previousDomain,
                        Connected = false,
                        Message = "Connection Disposed",
                    },
                    LdapJsonContext.Default.LdapActionOutput);
            }
        }

        private void Query(LdapArgs args, string taskId)
        {
            lock (_sessionLock)
            {
                if (ldapSession is null)
                {
                    messageManager.WriteError(taskId, "No active LDAP connection, try running ldap-connect first.", "not_connected");
                    return;
                }

                string ldapFilter = ConstructLdapFilter(args);
                string searchBase = string.IsNullOrEmpty(args.searchbase) ? GetBaseDN(domain) : args.searchbase;
                string[]? properties = ParseProperties(args.properties);

                try
                {
                    SearchRequest request = new(searchBase, ldapFilter, SearchScope.Subtree, properties)
                    {
                        TimeLimit = DefaultSearchTimeLimit,
                    };
                    object entries = ldapSession.Search(request);
                    List<LdapEntryOutput> output = ConvertSearchEntries(entries);
                    messageManager.WriteJson(taskId, output, LdapJsonContext.Default.ListLdapEntryOutput);
                }
                catch (Exception e)
                {
                    messageManager.WriteError(taskId, e.Message, "ldap_query_error");
                }
            }
        }

        private static List<LdapEntryOutput> ConvertSearchEntries(object entries)
        {
            if (entries is List<LdapEntryOutput> typedList)
            {
                return typedList;
            }

            var output = new List<LdapEntryOutput>();
            if (entries is not IEnumerable enumerable)
            {
                return output;
            }

            foreach (object? item in enumerable)
            {
                if (item is not SearchResultEntry entry)
                {
                    continue;
                }

                var attrMap = new Dictionary<string, List<string>>();
                if (entry.Attributes is not null)
                {
                    foreach (object? rawName in entry.Attributes.AttributeNames)
                    {
                        if (rawName is not string attrName)
                        {
                            continue;
                        }

                        DirectoryAttribute? dirAttr = entry.Attributes[attrName];
                        var encodedValues = new List<string>();
                        if (dirAttr is not null)
                        {
                            foreach (object? rawVal in dirAttr)
                            {
                                encodedValues.Add(EncodeAttributeValue(rawVal));
                            }
                        }

                        attrMap[attrName] = encodedValues;
                    }
                }

                output.Add(new LdapEntryOutput
                {
                    DistinguishedName = entry.DistinguishedName ?? string.Empty,
                    Attributes = attrMap,
                });
            }

            return output;
        }

        private static string EncodeAttributeValue(object? rawVal)
        {
            return rawVal switch
            {
                byte[] bytes => Convert.ToBase64String(bytes),
                string str => Convert.ToBase64String(Encoding.UTF8.GetBytes(str)),
                null => string.Empty,
                _ => Convert.ToBase64String(Encoding.UTF8.GetBytes(rawVal.ToString() ?? string.Empty)),
            };
        }
    }
}
