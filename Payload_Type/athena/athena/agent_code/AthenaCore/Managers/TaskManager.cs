using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Collections.Concurrent;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Managers
{
    public class TaskManager : ITaskManager
    {
        private ILogger logger { get; set; }
        public IAssemblyManager assemblyManager { get; set; }
        private IMessageManager messageManager { get; set; }
        private ITokenManager tokenManager { get; set; }
        private readonly ConcurrentDictionary<string, SemaphoreSlim> proxyDispatchGates = new();
        public TaskManager(ILogger logger, IAssemblyManager assemblyManager, IMessageManager messageManager, ITokenManager tokenManager)
        {
            this.logger = logger;
            this.assemblyManager = assemblyManager;
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
        }

        public Task StartTaskAsync(ServerJob job)
        {
            this.messageManager.AddJob(job);
            switch (job.task.command)
            {
                case "load":
                    try
                    {
                        LoadCommand? loadCommand = JsonSerializer.Deserialize(job.task.parameters, LoadCommandJsonContext.Default.LoadCommand);
                        if (loadCommand is null || string.IsNullOrEmpty(loadCommand.asm))
                        {
                            this.messageManager.WriteError(job.task.id, "Invalid load parameters.", "invalid_params");
                            break;
                        }

                        byte[] buf = Misc.Base64DecodeToByteArray(loadCommand.asm);
                        if (buf.Length == 0)
                        {
                            this.messageManager.WriteError(job.task.id, "Empty or invalid plugin payload.", "invalid_payload");
                            break;
                        }

                        if (this.assemblyManager.LoadPluginAsync(job.task.id, loadCommand.command, buf, out string? loadError))
                        {
                            LoadTaskResponse cr = new LoadTaskResponse()
                            {
                                completed = true,
                                user_output = JsonSerializer.Serialize(
                                    new LoadResultOutput { Command = loadCommand.command, Loaded = true },
                                    StructuredOutputJsonContext.Default.LoadResultOutput),
                                task_id = job.task.id,
                                commands = new List<CommandsResponse>()
                                {
                                    new CommandsResponse()
                                    {
                                        action = "add",
                                        cmd = loadCommand.command,
                                    }
                                }
                            };
                            this.messageManager.AddTaskResponse(cr);
                        }
                        else
                        {
                            LoadTaskResponse cr = new LoadTaskResponse()
                            {
                                completed = true,
                                status = "error",
                                user_output = JsonSerializer.Serialize(
                                    new LoadResultOutput
                                    {
                                        Command = loadCommand.command,
                                        Loaded = false,
                                        Error = string.IsNullOrWhiteSpace(loadError)
                                            ? $"Failed to load plugin {loadCommand.command}"
                                            : loadError,
                                    },
                                    StructuredOutputJsonContext.Default.LoadResultOutput),
                                task_id = job.task.id,
                                commands = new List<CommandsResponse>()
                            };
                            this.messageManager.AddTaskResponse(cr);
                        }
                    }
                    catch (Exception e)
                    {
                        this.messageManager.WriteError(job.task.id, $"Error loading plugin: {e.Message}", "load_error");
                    }
                    finally
                    {
                        this.messageManager.CompleteJob(job.task.id);
                    }
                    break;
                case "load-assembly":
                    try
                    {
                        LoadCommand? command = JsonSerializer.Deserialize(job.task.parameters, LoadCommandJsonContext.Default.LoadCommand);
                        if (command is null || string.IsNullOrEmpty(command.asm))
                        {
                            this.messageManager.WriteError(job.task.id, "Invalid load-assembly parameters.", "invalid_params");
                            break;
                        }

                        byte[] buf = Misc.Base64DecodeToByteArray(command.asm);
                        if (buf.Length == 0)
                        {
                            this.messageManager.WriteError(job.task.id, "Empty or invalid assembly payload.", "invalid_payload");
                            break;
                        }

                        this.assemblyManager.LoadAssemblyAsync(job.task.id, buf);
                    }
                    catch (Exception e)
                    {
                        this.messageManager.WriteError(job.task.id, $"Error loading assembly: {e.Message}", "load_error");
                    }
                    finally
                    {
                        this.messageManager.CompleteJob(job.task.id);
                    }
                    break;
                default:
                    _ = Task.Run(async () =>
                    {
                        if (!this.assemblyManager.TryGetPlugin(job.task.command, out IPlugin? plug) || plug is null)
                        {
                            this.messageManager.WriteError(job.task.id, "Plugin not found. Please load it.", "plugin_not_found");
                            return;
                        }

                        if (job.task.token == 0)
                        {
                            try
                            {
                                await plug.Execute(job);
                            }
                            catch (Exception e)
                            {
                                this.messageManager.WriteError(job.task.id, e.ToString(), "execution_error");
                            }
                            return;
                        }

                        try
                        {
                            tokenManager.RunTaskImpersonated(plug, job);
                        }
                        catch (Exception e)
                        {
                            this.messageManager.WriteError(job.task.id, e.ToString(), "impersonation_error");
                        }
                    });
                    break;
            }

            return Task.CompletedTask;
        }
        public async Task HandleServerResponses(List<ServerTaskingResponse> responses)
        {
            if (responses is null)
            {
                return;
            }

            List<Task> tasks = new List<Task>();
            foreach (var response in responses)
            {
                if (!this.messageManager.TryGetJob(response.task_id, out ServerJob? job) || job is null
                    || !this.assemblyManager.TryGetPlugin<IFilePlugin>(job.task.command, out var plugin) || plugin is null)
                {
                    continue;
                }

                if (job.task.token > 0)
                {
                    tasks.Add(Task.Run(() =>
                    {
                        try
                        {
                            tokenManager.HandleFilePluginImpersonated(plugin, job, response);
                        }
                        catch (Exception e)
                        {
                            messageManager.WriteError(response.task_id, e.ToString(), "file_plugin_error");
                        }
                    }));
                    continue;
                }

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        await plugin.HandleNextMessage(response);
                    }
                    catch (Exception e)
                    {
                        messageManager.WriteError(response.task_id, e.ToString(), "file_plugin_error");
                    }
                }));
            }

            await Task.WhenAll(tasks);
        }
        public async Task HandleProxyResponses(string type, List<ServerDatagram> responses)
        {
            if (responses is null || responses.Count == 0 || !this.assemblyManager.TryGetPlugin<IProxyPlugin>(type, out var plugin) || plugin is null)
            {
                return;
            }

            this.messageManager.NotifyProxyActivity();

            SemaphoreSlim gate = this.proxyDispatchGates.GetOrAdd(type, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var response in responses)
                {
                    await HandleProxyDatagramSafeAsync(plugin, response).ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }
        private async Task HandleProxyDatagramSafeAsync(IProxyPlugin plugin, ServerDatagram response)
        {
            try
            {
                await plugin.HandleDatagram(response);
            }
            catch (Exception e)
            {
                logger.Debug($"HandleDatagram error: {e.Message}");
            }
        }
        public async Task HandleDelegateResponses(List<DelegateMessage> responses)
        {
            if (responses is null)
            {
                return;
            }

            List<Task> tasks = new List<Task>();
            foreach (var response in responses)
            {
                if (!this.TryGetForwarderPlugin(response.c2_profile, out var plugin) || plugin is null)
                {
                    continue;
                }

                tasks.Add(HandleDelegateSafeAsync(plugin, response));
            }
            await Task.WhenAll(tasks);
        }
        private bool TryGetForwarderPlugin(string? c2Profile, out IForwarderPlugin? plugin)
        {
            if (string.IsNullOrEmpty(c2Profile))
            {
                plugin = null;
                return false;
            }

            if (!c2Profile.StartsWith("p2p-", StringComparison.OrdinalIgnoreCase)
                && this.assemblyManager.TryGetPlugin<IForwarderPlugin>($"p2p-{c2Profile}", out plugin)
                && plugin is not null)
            {
                return true;
            }

            return this.assemblyManager.TryGetPlugin<IForwarderPlugin>(c2Profile, out plugin)
                && plugin is not null;
        }
        private async Task HandleDelegateSafeAsync(IForwarderPlugin plugin, DelegateMessage response)
        {
            try
            {
                await plugin.ForwardDelegate(response);
            }
            catch (Exception e)
            {
                logger.Debug($"ForwardDelegate error: {e.Message}");
            }
        }
        public async Task HandleInteractiveResponses(List<InteractMessage> responses)
        {
            if (responses is null)
            {
                return;
            }

            List<Task> tasks = new List<Task>();
            foreach (var response in responses)
            {
                if (!this.messageManager.TryGetJob(response.task_id, out ServerJob? job) || job is null
                    || !this.assemblyManager.TryGetPlugin<IInteractivePlugin>(job.task.command, out var plugin) || plugin is null)
                {
                    continue;
                }

                if (job.task.token > 0)
                {
                    tasks.Add(Task.Run(() =>
                    {
                        try
                        {
                            tokenManager.HandleInteractivePluginImpersonated(plugin, job, response);
                        }
                        catch (Exception e)
                        {
                            logger.Debug($"HandleInteractivePluginImpersonated error: {e.Message}");
                        }
                    }));
                    continue;
                }

                tasks.Add(Task.Run(() =>
                {
                    try
                    {
                        plugin.Interact(response);
                    }
                    catch (Exception e)
                    {
                        logger.Debug($"Interact error: {e.Message}");
                    }
                }));
            }

            await Task.WhenAll(tasks);
        }
    }
}
