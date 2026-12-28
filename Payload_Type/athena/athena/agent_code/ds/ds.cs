using Agent.Interfaces;
using Agent.Models;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class DsEntryOutput
    {
        [JsonPropertyName("distinguished_name")]
        public string DistinguishedName { get; set; } = string.Empty;

        [JsonPropertyName("attributes")]
        public Dictionary<string, List<string>> Attributes { get; set; } = new();
    }

    internal sealed class DsActionOutput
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
    [JsonSerializable(typeof(List<DsEntryOutput>))]
    [JsonSerializable(typeof(DsActionOutput))]
    internal partial class DsJsonContext : JsonSerializerContext
    {
    }

    internal interface ILdapSession : IDisposable
    {
        void Bind();
        IReadOnlyList<SearchResultEntry> Search(SearchRequest request);
    }

    internal sealed class LdapConnectionSession : ILdapSession
    {
        private const int DefaultPageSize = 500;
        private const int LdapsPort = 636;

        private readonly LdapConnection _connection;

        public LdapConnectionSession(LdapDirectoryIdentifier identifier, NetworkCredential? credential)
        {
            _connection = credential is null
                ? new LdapConnection(identifier)
                : new LdapConnection(identifier, credential);

            _connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;

            if (identifier.PortNumber == LdapsPort)
            {
                _connection.SessionOptions.SecureSocketLayer = true;
            }
            else if (OperatingSystem.IsWindows())
            {
                _connection.SessionOptions.Signing = true;
                _connection.SessionOptions.Sealing = true;
            }
        }

        public void Bind() => _connection.Bind();

        public IReadOnlyList<SearchResultEntry> Search(SearchRequest request)
        {
            var results = new List<SearchResultEntry>();
            var pageControl = new PageResultRequestControl(DefaultPageSize);
            request.Controls.Add(pageControl);

            try
            {
                while (true)
                {
                    if (_connection.SendRequest(request) is not SearchResponse response)
                    {
                        throw new InvalidOperationException("LDAP server returned an unexpected response type.");
                    }

                    foreach (SearchResultEntry entry in response.Entries)
                    {
                        results.Add(entry);
                    }

                    PageResultResponseControl? pageResponse = response.Controls
                        .OfType<PageResultResponseControl>()
                        .FirstOrDefault();

                    if (pageResponse is null || pageResponse.Cookie.Length == 0)
                    {
                        break;
                    }

                    pageControl.Cookie = pageResponse.Cookie;
                }
            }
            finally
            {
                request.Controls.Remove(pageControl);
            }

            return results;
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
        private readonly IMessageManager _messageManager;
        private readonly Func<LdapDirectoryIdentifier, NetworkCredential?, ILdapSession> _sessionFactory;
        private ILdapSession? _ldapSession;
        private string _domain = string.Empty;

        public string Name => "ds";

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, (identifier, credential) => new LdapConnectionSession(identifier, credential))
        {
        }

        internal Plugin(IMessageManager messageManager, Func<LdapDirectoryIdentifier, NetworkCredential?, ILdapSession> sessionFactory)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(sessionFactory);
            _messageManager = messageManager;
            _sessionFactory = sessionFactory;
        }

        public Task Execute(ServerJob job)
        {
            DsArgs? args;
            try
            {
                args = WireJson.Deserialize<DsArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null || string.IsNullOrWhiteSpace(args.action))
            {
                _messageManager.WriteError(job.task.id, "Invalid parameters specified.", "invalid_arguments");
                return Task.CompletedTask;
            }

            switch (args.action.Trim().ToLowerInvariant())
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
                default:
                    _messageManager.WriteError(job.task.id, "No valid command specified", "invalid_action");
                    break;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
            ILdapSession? sessionToDispose;
            lock (_sessionLock)
            {
                sessionToDispose = _ldapSession;
                _ldapSession = null;
                _domain = string.Empty;
            }

            sessionToDispose?.Dispose();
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

        internal static bool TryConstructLdapFilter(DsArgs args, out string filter, out string? error)
        {
            string categoryFilter = string.Empty;
            if (!string.IsNullOrWhiteSpace(args.objectcategory))
            {
                string category = args.objectcategory.Trim();
                if (!CategoryFilters.TryGetValue(category, out string? mapped))
                {
                    filter = string.Empty;
                    error = $"Invalid object category '{category}'. Valid values: {string.Join(", ", CategoryFilters.Keys)}.";
                    return false;
                }

                categoryFilter = mapped;
            }

            string customFilter = NormalizeFilterClause(args.ldapfilter);
            error = null;

            if (string.IsNullOrEmpty(customFilter))
            {
                filter = string.IsNullOrEmpty(categoryFilter) ? DefaultFilter : categoryFilter;
                return true;
            }

            filter = string.IsNullOrEmpty(categoryFilter) ? customFilter : $"(&{categoryFilter}{customFilter})";
            return true;
        }

        private static string NormalizeFilterClause(string? rawFilter)
        {
            if (string.IsNullOrWhiteSpace(rawFilter))
            {
                return string.Empty;
            }

            string trimmed = rawFilter.Trim();
            return trimmed.StartsWith('(') && trimmed.EndsWith(')') ? trimmed : $"({trimmed})";
        }

        private void Connect(DsArgs args, string taskId)
        {
            if (!TryGetDomain(args, out string resolvedDomain))
            {
                _messageManager.WriteError(taskId, "Failed to identify domain, please specify using the domain switch", "missing_domain");
                return;
            }

            if (!TryCreateCredential(args, resolvedDomain, out NetworkCredential? credential, out string? credError))
            {
                _messageManager.WriteError(taskId, credError!, "invalid_arguments");
                return;
            }

            ILdapSession? newSession = null;
            ILdapSession? previousSession = null;
            try
            {
                LdapDirectoryIdentifier directoryIdentifier = GetLdapDirectoryIdentifier(args, resolvedDomain);
                newSession = _sessionFactory(directoryIdentifier, credential);
                newSession.Bind();

                lock (_sessionLock)
                {
                    previousSession = _ldapSession;
                    _ldapSession = newSession;
                    _domain = resolvedDomain;
                }
            }
            catch (Exception e)
            {
                newSession?.Dispose();
                _messageManager.WriteError(taskId, e.Message, "ldap_bind_error");
                return;
            }

            SafeDispose(previousSession);
            string targetHost = string.IsNullOrWhiteSpace(args.server) ? resolvedDomain : args.server.Trim();
            string evMsg = string.IsNullOrWhiteSpace(args.username)
                ? $"LDAP bind {targetHost}"
                : $"LDAP bind {targetHost} as {args.username.Trim()}";
            WriteActionOutput(
                taskId,
                "connect",
                resolvedDomain,
                connected: true,
                $"Successfully bound to LDAP at {resolvedDomain}",
                MessageManagerExtensions.CreateEventMap("nc", evMsg, targetHost));
        }

        private static bool TryGetDomain(DsArgs args, out string resolvedDomain)
        {
            if (!string.IsNullOrWhiteSpace(args.domain))
            {
                resolvedDomain = args.domain.Trim();
                return true;
            }

            resolvedDomain = ResolveDefaultDomain().Trim();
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

        private static bool TryCreateCredential(DsArgs args, string targetDomain, out NetworkCredential? credential, out string? error)
        {
            bool hasUsername = !string.IsNullOrWhiteSpace(args.username);
            bool hasPassword = !string.IsNullOrEmpty(args.password);

            if (hasUsername != hasPassword)
            {
                credential = null;
                error = "Both username and password must be specified when providing credentials.";
                return false;
            }

            error = null;
            if (!hasUsername)
            {
                credential = null;
                return true;
            }

            string username = args.username!.Trim();
            bool hasExplicitDomain = username.Contains('\\') || username.Contains('@');
            credential = hasExplicitDomain
                ? new NetworkCredential(username, args.password)
                : new NetworkCredential(username, args.password, targetDomain);
            return true;
        }

        internal static LdapDirectoryIdentifier GetLdapDirectoryIdentifier(DsArgs args, string targetDomain)
        {
            string target = string.IsNullOrWhiteSpace(args.server) ? targetDomain : args.server.Trim();

            if (TryParseHostPort(target, out string host, out int port))
            {
                return new LdapDirectoryIdentifier(host, port);
            }

            return new LdapDirectoryIdentifier(target);
        }

        private static bool TryParseHostPort(string target, out string host, out int port)
        {
            host = string.Empty;
            port = 0;

            if (target.StartsWith('['))
            {
                int closingBracket = target.IndexOf(']');
                if (closingBracket <= 1 || closingBracket + 2 >= target.Length || target[closingBracket + 1] != ':')
                {
                    return false;
                }

                if (!int.TryParse(target[(closingBracket + 2)..], out port) || port is < 1 or > 65535)
                {
                    return false;
                }

                host = target[1..closingBracket];
                return true;
            }

            int colonIndex = target.LastIndexOf(':');
            if (colonIndex <= 0 || target.IndexOf(':') != colonIndex)
            {
                return false;
            }

            if (!int.TryParse(target[(colonIndex + 1)..], out port) || port is < 1 or > 65535)
            {
                return false;
            }

            host = target[..colonIndex];
            return true;
        }

        private void Disconnect(string taskId)
        {
            ILdapSession? sessionToDispose;
            string previousDomain;
            lock (_sessionLock)
            {
                sessionToDispose = _ldapSession;
                previousDomain = _domain;
                _ldapSession = null;
                _domain = string.Empty;
            }

            if (sessionToDispose is null)
            {
                WriteActionOutput(taskId, "disconnect", string.Empty, connected: false, "No active LDAP connection.");
                return;
            }

            sessionToDispose.Dispose();
            WriteActionOutput(taskId, "disconnect", previousDomain, connected: false, "Connection Disposed");
        }

        private void Query(DsArgs args, string taskId)
        {
            if (!TryConstructLdapFilter(args, out string ldapFilter, out string? filterError))
            {
                _messageManager.WriteError(taskId, filterError!, "invalid_arguments");
                return;
            }

            ILdapSession? session;
            string currentDomain;
            lock (_sessionLock)
            {
                session = _ldapSession;
                currentDomain = _domain;
            }

            if (session is null)
            {
                _messageManager.WriteError(taskId, "No active LDAP connection, try running ds connect first.", "not_connected");
                return;
            }

            string searchBase = string.IsNullOrWhiteSpace(args.searchbase) ? GetBaseDN(currentDomain) : args.searchbase.Trim();
            string[]? properties = ParseProperties(args.properties);

            try
            {
                SearchRequest request = new(searchBase, ldapFilter, SearchScope.Subtree, properties)
                {
                    TimeLimit = DefaultSearchTimeLimit,
                };
                IReadOnlyList<SearchResultEntry> entries = session.Search(request);
                List<DsEntryOutput> output = ConvertSearchEntries(entries);
                _messageManager.WriteJson(
                    taskId,
                    output,
                    DsJsonContext.Default.ListDsEntryOutput,
                    MessageManagerExtensions.CreateEventMap("nc", $"LDAP query {searchBase} {ldapFilter}", currentDomain));
            }
            catch (Exception e)
            {
                _messageManager.WriteError(taskId, e.Message, "ldap_query_error");
            }
        }

        private void WriteActionOutput(
            string taskId,
            string action,
            string targetDomain,
            bool connected,
            string message,
            Dictionary<string, string>? processResponse = null)
        {
            _messageManager.WriteJson(
                taskId,
                new DsActionOutput
                {
                    Action = action,
                    Domain = targetDomain,
                    Connected = connected,
                    Message = message,
                },
                DsJsonContext.Default.DsActionOutput,
                processResponse);
        }

        private static void SafeDispose(IDisposable? disposable)
        {
            try
            {
                disposable?.Dispose();
            }
            catch
            {
                // Ignore cleanup failures from an already-replaced session.
            }
        }

        private static List<DsEntryOutput> ConvertSearchEntries(IReadOnlyList<SearchResultEntry> entries)
        {
            var output = new List<DsEntryOutput>(entries.Count);
            foreach (SearchResultEntry entry in entries)
            {
                output.Add(ConvertEntry(entry));
            }

            return output;
        }

        private static DsEntryOutput ConvertEntry(SearchResultEntry entry)
        {
            var attrMap = new Dictionary<string, List<string>>();
            if (entry.Attributes is not null)
            {
                foreach (string attrName in entry.Attributes.AttributeNames)
                {
                    DirectoryAttribute? dirAttr = entry.Attributes[attrName];
                    attrMap[attrName] = EncodeAttributeValues(dirAttr);
                }
            }

            return new DsEntryOutput
            {
                DistinguishedName = entry.DistinguishedName ?? string.Empty,
                Attributes = attrMap,
            };
        }

        private static List<string> EncodeAttributeValues(DirectoryAttribute? dirAttr)
        {
            if (dirAttr is null || dirAttr.Count == 0)
            {
                return new List<string>();
            }

            object[] rawValues = dirAttr.GetValues(typeof(byte[]));
            var encodedValues = new List<string>(rawValues.Length);
            foreach (byte[] bytes in rawValues)
            {
                encodedValues.Add(Convert.ToBase64String(bytes));
            }

            return encodedValues;
        }
    }
}
