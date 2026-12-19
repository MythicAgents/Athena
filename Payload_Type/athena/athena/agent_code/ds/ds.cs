using Agent.Interfaces;
using Agent.Models;
using System.DirectoryServices.Protocols;
using System.Net;

namespace Agent
{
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

        private readonly Func<LdapDirectoryIdentifier, NetworkCredential?, ILdapSession> _sessionFactory;
        private ILdapSession? ldapSession;
        private string domain = string.Empty;

        public string Name => "ds";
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
            DsArgs? args;
            try
            {
                args = WireJson.Deserialize<DsArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteLine($"Failed to parse arguments: {e.Message}", job.task.id, true, "error");
                return Task.CompletedTask;
            }

            if (args is null || string.IsNullOrEmpty(args.action))
            {
                messageManager.WriteLine("Invalid parameters specified.", job.task.id, true, "error");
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
                    messageManager.WriteLine("No valid command specified", job.task.id, true, "error");
                    break;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
            ldapSession?.Dispose();
            ldapSession = null;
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

        internal static string ConstructLdapFilter(DsArgs args)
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
            messageManager.WriteLine("Not implemented yet!", taskId, true, "error");
        }

        private void Connect(DsArgs args, string taskId)
        {
            if (!TryGetDomain(args, out string resolvedDomain))
            {
                messageManager.WriteLine("Failed to identify domain, please specify using the domain switch", taskId, true, "error");
                return;
            }

            domain = resolvedDomain;
            ldapSession?.Dispose();
            ldapSession = null;

            LdapDirectoryIdentifier directoryIdentifier = GetLdapDirectoryIdentifier(args);
            NetworkCredential? credential = CreateCredential(args);
            ldapSession = _sessionFactory(directoryIdentifier, credential);

            try
            {
                ldapSession.Bind();
                messageManager.WriteLine($"Successfully bound to LDAP at {domain}", taskId, true);
            }
            catch (Exception e)
            {
                ldapSession?.Dispose();
                ldapSession = null;
                messageManager.WriteLine(e.ToString(), taskId, true, "error");
            }
        }

        private static bool TryGetDomain(DsArgs args, out string resolvedDomain)
        {
            if (!string.IsNullOrEmpty(args.domain))
            {
                resolvedDomain = args.domain;
                return true;
            }

            resolvedDomain = OperatingSystem.IsWindows()
                ? Environment.GetEnvironmentVariable("USERDNSDOMAIN") ?? string.Empty
                : OperatingSystem.IsLinux()
                    ? Environment.GetEnvironmentVariable("DOMAIN") ?? string.Empty
                    : string.Empty;

            return !string.IsNullOrEmpty(resolvedDomain);
        }

        private NetworkCredential? CreateCredential(DsArgs args)
        {
            if (!string.IsNullOrEmpty(args.username) && !string.IsNullOrEmpty(args.password))
            {
                return new NetworkCredential(args.username, args.password, domain);
            }

            return null;
        }

        private LdapDirectoryIdentifier GetLdapDirectoryIdentifier(DsArgs args)
        {
            string target = string.IsNullOrEmpty(args.server) ? domain : args.server;
            return new LdapDirectoryIdentifier(target);
        }

        private void Disconnect(string taskId)
        {
            if (ldapSession is null)
            {
                messageManager.WriteLine("No active LDAP connection.", taskId, true);
                return;
            }

            ldapSession.Dispose();
            ldapSession = null;
            domain = string.Empty;
            messageManager.WriteLine("Connection Disposed", taskId, true);
        }

        private void Query(DsArgs args, string taskId)
        {
            if (ldapSession is null)
            {
                messageManager.WriteLine("No active LDAP connection, try running ds connect first.", taskId, true, "error");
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
                messageManager.WriteLine(WireJson.Serialize(entries), taskId, true);
            }
            catch (Exception e)
            {
                messageManager.WriteLine(e.ToString(), taskId, true, "error");
            }
        }
    }
}
