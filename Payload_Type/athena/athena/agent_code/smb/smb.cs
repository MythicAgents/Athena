using Agent.Interfaces;
using Agent.Models;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Agent
{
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
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = $"Failed to parse parameters: {ex.Message}",
                    status = "error",
                    completed = true,
                });
                return;
            }

            if (args is null)
            {
                messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = job.task.id,
                    user_output = "Invalid parameters.",
                    status = "error",
                    completed = true,
                });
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
                    this.messageManager.AddTaskResponse(new TaskResponse()
                    {
                        task_id = job.task.id,
                        user_output = $"Unknown action: {args.action}",
                        status = "error",
                        completed = true,
                    });
                    break;
            }
        }

        private async Task HandleUnlink(SmbLinkArgs args, string taskId)
        {
            string linkId = ResolveLinkId(args);
            SmbLink? unlinked = await UnlinkForwarder(linkId);
            if (unlinked is null)
            {
                this.messageManager.AddTaskResponse(new TaskResponse()
                {
                    task_id = taskId,
                    user_output = "Failed to unlink.",
                    status = "error",
                    completed = true,
                });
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

            string output = string.IsNullOrEmpty(unlinked.linked_agent_id)
                ? "Link removed."
                : $"Link removed.\r\n{sourceUuid} -x- {unlinked.linked_agent_id}";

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
            var link = new SmbLink(messageManager, logger, args, config.uuid ?? string.Empty, task_id);

            //Add it to the tracker with our randomly generated guid
            if (this.forwarders.TryAdd(linkId, link))
            {
                //Attempt to link it
                EdgeResponse err = await link.Link();
                if (!link.connected)
                {
                    this.forwarders.TryRemove(linkId, out _);
                }

                this.messageManager.AddTaskResponse(err);
                return;
            }

            //This gets sent if we already linked to this guid, but should never practically hit.
            this.messageManager.AddTaskResponse(new TaskResponse()
            {
                task_id = task_id,
                user_output = "Link already exists.",
                status = "error",
                completed = true
            });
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
            var fwdr = this.forwarders.FirstOrDefault(a =>
                a.Value.linked_agent_id == dm.uuid || a.Value.linked_agent_id == dm.new_uuid);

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

        public async Task ListConnections(ServerJob job)
        {
            this.messageManager.AddTaskResponse(new TaskResponse()
            {
                user_output = WireJson.Serialize(this.forwarders),
                task_id = job.task.id,
                completed = true,

            });
        }
    }
}
