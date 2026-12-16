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
                args = JsonSerializer.Deserialize<SmbLinkArgs>(job.task.parameters);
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

            switch (args.action)
            {
                case "link":
                    await CreateNewLink(args, job.task.id);
                    break;
                case "unlink":
                    string linkId = ResolveLinkId(args);
                    if (await UnlinkForwarder(linkId))
                    {
                        this.messageManager.AddTaskResponse(new TaskResponse()
                        {
                            task_id = job.task.id,
                            user_output = "Link removed.",
                            status = "",
                            completed = true,
                        });
                    }
                    else
                    {
                        this.messageManager.AddTaskResponse(new TaskResponse()
                        {
                            task_id = job.task.id,
                            user_output = "Failed to unlink.",
                            status = "error",
                            completed = true,
                        });
                    }
                    break;
                case "list":
                    await ListConnections(job);
                    break;
                default:
                    break;
            }
        }

        private string ResolveLinkId(SmbLinkArgs args)
        {
            if (!string.IsNullOrEmpty(args.link_id))
            {
                return args.link_id;
            }

            if (!string.IsNullOrEmpty(args.hostname) || !string.IsNullOrEmpty(args.pipename))
            {
                var match = this.forwarders.FirstOrDefault(kvp =>
                    (string.IsNullOrEmpty(args.hostname) ||
                     string.Equals(kvp.Value.Hostname, args.hostname, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(kvp.Value.linked_agent_id, args.hostname, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(kvp.Key, args.hostname, StringComparison.OrdinalIgnoreCase)) &&
                    (string.IsNullOrEmpty(args.pipename) ||
                     string.Equals(kvp.Value.Pipename, args.pipename, StringComparison.OrdinalIgnoreCase)));

                if (!string.IsNullOrEmpty(match.Key))
                {
                    return match.Key;
                }
            }

            if (this.forwarders.Count == 1)
            {
                return this.forwarders.First().Key;
            }

            return string.Empty;
        }

        public async Task CreateNewLink(SmbLinkArgs args, string task_id)
        {
            //Create a new guid to track our link
            string linkId = Guid.NewGuid().ToString();

            //Create our new SmbLink object
            var link = new SmbLink(messageManager, logger, args, config.uuid, task_id);

            //Add it to the tracker with our randomly generated guid
            if (this.forwarders.TryAdd(linkId, link))
            {
                //Attempt to link it
                EdgeResponse err = await link.Link();
                this.messageManager.AddTaskResponse(err.ToJson());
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

        public async Task<bool> UnlinkForwarder(string linkId)
        {
            if (string.IsNullOrEmpty(linkId) || !this.forwarders.TryGetValue(linkId, out var link))
            {
                return false;
            }

            return await link.Unlink() && this.forwarders.TryRemove(linkId, out _);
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
                user_output = JsonSerializer.Serialize(this.forwarders),
                task_id = job.task.id,
                completed = true,

            });
        }
    }
}
