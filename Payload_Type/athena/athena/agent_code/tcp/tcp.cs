using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class TcpActionOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("hostname")]
        public string Hostname { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        public int Port { get; set; }

        [JsonPropertyName("link_id")]
        public string LinkId { get; set; } = string.Empty;

        [JsonPropertyName("linked_agent_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LinkedAgentId { get; set; }

        [JsonPropertyName("source_uuid")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SourceUuid { get; set; }

        [JsonPropertyName("success")]
        public bool Success { get; set; }
    }

    internal sealed class TcpLinkEntryOutput
    {
        [JsonPropertyName("link_id")]
        public string LinkId { get; set; } = string.Empty;

        [JsonPropertyName("hostname")]
        public string Hostname { get; set; } = string.Empty;

        [JsonPropertyName("port")]
        public int Port { get; set; }

        [JsonPropertyName("linked_agent_id")]
        public string LinkedAgentId { get; set; } = string.Empty;

        [JsonPropertyName("connected")]
        public bool Connected { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(TcpActionOutput))]
    [JsonSerializable(typeof(List<TcpLinkEntryOutput>))]
    internal partial class TcpJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin, IForwarderPlugin
    {
        public string Name => "tcp";

        private readonly IAgentConfig _config;
        private readonly IMessageManager _messageManager;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<string, TcpLink> _forwarders = new();

        public Plugin(
            IMessageManager messageManager,
            IAgentConfig config,
            ILogger logger,
            ITokenManager tokenManager,
            ISpawner spawner,
            IPythonManager pythonManager)
        {
            _messageManager = messageManager;
            _config = config;
            _logger = logger;
        }

        public async Task Execute(ServerJob job)
        {
            TcpLinkArgs? args;
            try
            {
                args = WireJson.Deserialize<TcpLinkArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                _messageManager.WriteError(job.task.id, $"Failed to parse parameters: {ex.Message}", "invalid_parameters");
                return;
            }

            if (args is null)
            {
                _messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_parameters");
                return;
            }

            string action = args.action?.Trim().ToLowerInvariant() ?? string.Empty;
            switch (action)
            {
                case "link":
                    await CreateNewLink(args, job.task.id);
                    break;
                case "unlink":
                    await HandleUnlink(args, job.task.id);
                    break;
                case "list":
                    await ListConnections(job);
                    break;
                default:
                    _messageManager.WriteError(job.task.id, $"Unknown action: {args.action}", "invalid_action");
                    break;
            }
        }

        public async Task CreateNewLink(TcpLinkArgs args, string taskId)
        {
            if (string.IsNullOrWhiteSpace(args.EffectiveHost) || args.port is < 1 or > 65535)
            {
                _messageManager.WriteError(taskId, "A valid hostname and port (1-65535) are required.", "invalid_parameters");
                return;
            }

            string linkId = Guid.NewGuid().ToString();
            var link = new TcpLink(_messageManager, _logger, args, _config.uuid ?? string.Empty, taskId, linkId);
            if (!_forwarders.TryAdd(linkId, link))
            {
                _messageManager.WriteError(taskId, "Link already exists.", "tcp_link_exists");
                return;
            }

            EdgeResponse response = await link.Link();
            if (!link.connected)
            {
                _forwarders.TryRemove(linkId, out _);
            }
            else
            {
                await EvictStaleLinksForPeerAsync(link);
                response.process_response = MessageManagerExtensions.CreateEventMap(
                    "nc",
                    $"TCP peer link {link.Hostname}:{link.Port}",
                    link.Hostname);
            }

            _messageManager.AddTaskResponse(response);
        }

        private async Task EvictStaleLinksForPeerAsync(TcpLink link)
        {
            // Remove disconnected entries for the same peer so ForwardDelegate always
            // picks the fresh link instead of a stale one earlier in the dictionary.
            foreach (KeyValuePair<string, TcpLink> kvp in _forwarders)
            {
                if (ReferenceEquals(kvp.Value, link) || kvp.Value.connected)
                {
                    continue;
                }

                bool samePeer = !string.IsNullOrEmpty(link.linked_agent_id) &&
                    string.Equals(kvp.Value.linked_agent_id, link.linked_agent_id, StringComparison.OrdinalIgnoreCase);
                if (!samePeer &&
                    string.Equals(kvp.Value.Hostname, link.Hostname, StringComparison.OrdinalIgnoreCase) &&
                    kvp.Value.Port == link.Port)
                {
                    samePeer = true;
                }

                if (samePeer && _forwarders.TryRemove(kvp.Key, out TcpLink? stale))
                {
                    await stale.Unlink();
                }
            }
        }

        public async Task<TcpLink?> UnlinkForwarder(string linkId)
        {
            if (string.IsNullOrEmpty(linkId) || !_forwarders.TryRemove(linkId, out TcpLink? link))
            {
                return null;
            }

            await link.Unlink();
            return link;
        }

        public async Task ForwardDelegate(DelegateMessage dm)
        {
            // Prefer a live connection: a dead link for the same UUID may precede a
            // re-linked one in the dictionary and silently drop traffic.
            KeyValuePair<string, TcpLink> entry = _forwarders.FirstOrDefault(a =>
                a.Value.connected && (a.Value.linked_agent_id == dm.uuid || a.Value.linked_agent_id == dm.new_uuid));
            if (entry.Value is null)
            {
                entry = _forwarders.FirstOrDefault(a =>
                    a.Value.linked_agent_id == dm.uuid || a.Value.linked_agent_id == dm.new_uuid);
            }

            if (entry.Value is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(dm.new_uuid))
            {
                entry.Value.linked_agent_id = dm.new_uuid;
            }

            await entry.Value.ForwardDelegateMessage(dm);
        }

        public Task ListConnections(ServerJob job)
        {
            List<TcpLinkEntryOutput> entries = _forwarders
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new TcpLinkEntryOutput
                {
                    LinkId = kvp.Key,
                    Hostname = kvp.Value.Hostname,
                    Port = kvp.Value.Port,
                    LinkedAgentId = kvp.Value.linked_agent_id,
                    Connected = kvp.Value.connected,
                })
                .ToList();

            _messageManager.WriteJson(job.task.id, entries, TcpJsonContext.Default.ListTcpLinkEntryOutput);
            return Task.CompletedTask;
        }

        private async Task HandleUnlink(TcpLinkArgs args, string taskId)
        {
            string linkId = ResolveLinkId(args);
            TcpLink? unlinked = await UnlinkForwarder(linkId);
            if (unlinked is null)
            {
                _messageManager.WriteError(taskId, "Failed to unlink.", "tcp_unlink_error");
                return;
            }

            string sourceUuid = _config.uuid ?? string.Empty;
            var edges = new List<Edge>();
            if (!string.IsNullOrEmpty(unlinked.linked_agent_id))
            {
                edges.Add(new Edge
                {
                    source = sourceUuid,
                    destination = unlinked.linked_agent_id,
                    action = "remove",
                    c2_profile = "tcp",
                    metadata = string.Empty,
                });
            }

            string output = JsonSerializer.Serialize(
                new TcpActionOutput
                {
                    Action = "unlink",
                    Hostname = unlinked.Hostname,
                    Port = unlinked.Port,
                    LinkId = linkId,
                    LinkedAgentId = string.IsNullOrEmpty(unlinked.linked_agent_id) ? null : unlinked.linked_agent_id,
                    SourceUuid = string.IsNullOrEmpty(sourceUuid) ? null : sourceUuid,
                    Success = true,
                },
                TcpJsonContext.Default.TcpActionOutput);

            _messageManager.AddTaskResponse(new EdgeResponse
            {
                task_id = taskId,
                user_output = output,
                status = string.Empty,
                completed = true,
                edges = edges,
            });
        }

        private string ResolveLinkId(TcpLinkArgs args)
        {
            string linkId = args.link_id?.Trim() ?? string.Empty;
            string hostname = args.EffectiveHost;
            int port = args.port;

            if (!string.IsNullOrEmpty(linkId))
            {
                return FindMatchingLinkKey(linkId, port);
            }

            if (!string.IsNullOrEmpty(hostname) || port > 0)
            {
                return FindMatchingLinkKey(hostname, port);
            }

            return _forwarders.Count == 1 ? _forwarders.First().Key : string.Empty;
        }

        private string FindMatchingLinkKey(string target, int port)
        {
            KeyValuePair<string, TcpLink> match = _forwarders.FirstOrDefault(kvp =>
                (string.IsNullOrEmpty(target) || MatchesLinkTarget(kvp.Key, kvp.Value, target)) &&
                (port <= 0 || kvp.Value.Port == port));
            return match.Key ?? string.Empty;
        }

        private static bool MatchesLinkTarget(string linkKey, TcpLink link, string target) =>
            string.Equals(linkKey, target, StringComparison.OrdinalIgnoreCase)
            || string.Equals(link.linked_agent_id, target, StringComparison.OrdinalIgnoreCase)
            || string.Equals(link.InitialLinkedAgentId, target, StringComparison.OrdinalIgnoreCase)
            || string.Equals(link.Hostname, target, StringComparison.OrdinalIgnoreCase);
    }
}
