using Agent.Interfaces;
using Agent.Models;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent
{
    internal sealed class SmbActionOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("hostname")]
        public string Hostname { get; set; } = string.Empty;

        [JsonPropertyName("pipename")]
        public string Pipename { get; set; } = string.Empty;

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

    internal sealed class SmbLinkEntryOutput
    {
        [JsonPropertyName("link_id")]
        public string LinkId { get; set; } = string.Empty;

        [JsonPropertyName("hostname")]
        public string Hostname { get; set; } = string.Empty;

        [JsonPropertyName("pipename")]
        public string Pipename { get; set; } = string.Empty;

        [JsonPropertyName("linked_agent_id")]
        public string LinkedAgentId { get; set; } = string.Empty;

        [JsonPropertyName("connected")]
        public bool Connected { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(SmbActionOutput))]
    [JsonSerializable(typeof(List<SmbLinkEntryOutput>))]
    internal partial class SmbJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin, IForwarderPlugin
    {
        public string Name => "smb";
        private IAgentConfig config { get; set; }
        private IMessageManager messageManager { get; set; }
        private ILogger logger { get; set; }
        private ConcurrentDictionary<string, SmbLink> forwarders = new ConcurrentDictionary<string, SmbLink>();
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.config = config;
            this.logger = logger;
        }

        public async Task Execute(ServerJob job)
        {
            SmbLinkArgs? args;
            try
            {
                args = WireJson.Deserialize<SmbLinkArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse parameters: {ex.Message}", "invalid_parameters");
                return;
            }

            if (args is null)
            {
                messageManager.WriteError(job.task.id, "Invalid parameters.", "invalid_parameters");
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
                    this.messageManager.WriteError(job.task.id, $"Unknown action: {args.action}", "invalid_action");
                    break;
            }
        }

        private async Task HandleUnlink(SmbLinkArgs args, string taskId)
        {
            string linkId = ResolveLinkId(args);
            SmbLink? unlinked = await UnlinkForwarder(linkId);
            if (unlinked is null)
            {
                this.messageManager.WriteError(taskId, "Failed to unlink.", "smb_unlink_error");
                return;
            }

            string sourceUuid = this.config.uuid ?? string.Empty;
            var edges = new List<Edge>();
            if (!string.IsNullOrEmpty(unlinked.linked_agent_id))
            {
                edges.Add(new Edge
                {
                    source = sourceUuid,
                    destination = unlinked.linked_agent_id,
                    action = "remove",
                    c2_profile = "smb",
                    metadata = string.Empty,
                });
            }

            string output = JsonSerializer.Serialize(
                new SmbActionOutput
                {
                    Action = "unlink",
                    Hostname = unlinked.Hostname,
                    Pipename = unlinked.Pipename,
                    LinkId = linkId,
                    LinkedAgentId = string.IsNullOrEmpty(unlinked.linked_agent_id) ? null : unlinked.linked_agent_id,
                    SourceUuid = string.IsNullOrEmpty(sourceUuid) ? null : sourceUuid,
                    Success = true,
                },
                SmbJsonContext.Default.SmbActionOutput);

            this.messageManager.AddTaskResponse(new EdgeResponse
            {
                task_id = taskId,
                user_output = output,
                status = string.Empty,
                completed = true,
                edges = edges,
            });
        }

        private string ResolveLinkId(SmbLinkArgs args)
        {
            string linkId = args.link_id?.Trim() ?? string.Empty;
            string hostname = args.hostname?.Trim() ?? string.Empty;
            string pipename = args.pipename?.Trim() ?? string.Empty;

            if (!string.IsNullOrEmpty(linkId))
            {
                return FindMatchingLinkKey(linkId, pipename);
            }

            if (!string.IsNullOrEmpty(hostname) || !string.IsNullOrEmpty(pipename))
            {
                return FindMatchingLinkKey(hostname, pipename);
            }

            if (this.forwarders.Count == 1)
            {
                return this.forwarders.First().Key;
            }

            return string.Empty;
        }

        private string FindMatchingLinkKey(string target, string pipename)
        {
            var match = this.forwarders.FirstOrDefault(kvp =>
                (string.IsNullOrEmpty(target) || MatchesLinkTarget(kvp.Key, kvp.Value, target)) &&
                (string.IsNullOrEmpty(pipename) ||
                 string.Equals(kvp.Value.Pipename, pipename, StringComparison.OrdinalIgnoreCase)));

            return match.Key ?? string.Empty;
        }

        private static bool MatchesLinkTarget(string linkKey, SmbLink link, string target)
        {
            return string.Equals(linkKey, target, StringComparison.OrdinalIgnoreCase)
                || string.Equals(link.linked_agent_id, target, StringComparison.OrdinalIgnoreCase)
                || string.Equals(link.InitialLinkedAgentId, target, StringComparison.OrdinalIgnoreCase)
                || string.Equals(link.Hostname, target, StringComparison.OrdinalIgnoreCase);
        }

        public async Task CreateNewLink(SmbLinkArgs args, string task_id)
        {
            //Create a new guid to track our link
            string linkId = Guid.NewGuid().ToString();

            //Create our new SmbLink object
            var link = new SmbLink(messageManager, logger, args, config.uuid ?? string.Empty, task_id, linkId);

            //Add it to the tracker with our randomly generated guid
            if (this.forwarders.TryAdd(linkId, link))
            {
                //Attempt to link it
                EdgeResponse err = await link.Link();
                if (!link.connected)
                {
                    this.forwarders.TryRemove(linkId, out _);
                }
                else
                {
                    await EvictStaleLinksForPeerAsync(link);
                    err.process_response = MessageManagerExtensions.CreateEventMap(
                        "nc",
                        $@"SMB named pipe \\{link.Hostname}\pipe\{link.Pipename}",
                        link.Hostname);
                }

                this.messageManager.AddTaskResponse(err);
                return;
            }

            //This gets sent if we already linked to this guid, but should never practically hit.
            this.messageManager.WriteError(task_id, "Link already exists.", "smb_link_exists");
        }

        private async Task EvictStaleLinksForPeerAsync(SmbLink link)
        {
            foreach (KeyValuePair<string, SmbLink> kvp in this.forwarders)
            {
                if (ReferenceEquals(kvp.Value, link) || kvp.Value.connected)
                {
                    continue;
                }

                bool samePeer = !string.IsNullOrEmpty(link.linked_agent_id) &&
                    string.Equals(kvp.Value.linked_agent_id, link.linked_agent_id, StringComparison.OrdinalIgnoreCase);
                if (!samePeer &&
                    string.Equals(kvp.Value.Hostname, link.Hostname, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(kvp.Value.Pipename, link.Pipename, StringComparison.OrdinalIgnoreCase))
                {
                    samePeer = true;
                }

                if (samePeer && this.forwarders.TryRemove(kvp.Key, out SmbLink? stale))
                {
                    await stale.Unlink();
                }
            }
        }

        public async Task<SmbLink?> UnlinkForwarder(string linkId)
        {
            if (string.IsNullOrEmpty(linkId) || !this.forwarders.TryRemove(linkId, out var link))
            {
                return null;
            }

            await link.Unlink();
            return link;
        }

        public async Task ForwardDelegate(DelegateMessage dm)
        {
            // Prefer a live connection so a dead link for the same UUID cannot shadow a re-linked peer.
            var fwdr = this.forwarders.FirstOrDefault(a =>
                a.Value.connected && (a.Value.linked_agent_id == dm.uuid || a.Value.linked_agent_id == dm.new_uuid));
            if (fwdr.Value is null)
            {
                fwdr = this.forwarders.FirstOrDefault(a =>
                    a.Value.linked_agent_id == dm.uuid || a.Value.linked_agent_id == dm.new_uuid);
            }

            if (fwdr.Value is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(dm.new_uuid))
            {
                fwdr.Value.linked_agent_id = dm.new_uuid;
            }

            await fwdr.Value.ForwardDelegateMessage(dm);
        }

        public Task ListConnections(ServerJob job)
        {
            List<SmbLinkEntryOutput> entries = this.forwarders
                .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kvp => new SmbLinkEntryOutput
                {
                    LinkId = kvp.Key,
                    Hostname = kvp.Value.Hostname,
                    Pipename = kvp.Value.Pipename,
                    LinkedAgentId = kvp.Value.linked_agent_id,
                    Connected = kvp.Value.connected,
                })
                .ToList();

            this.messageManager.WriteJson(job.task.id, entries, SmbJsonContext.Default.ListSmbLinkEntryOutput);
            return Task.CompletedTask;
        }
    }
}
