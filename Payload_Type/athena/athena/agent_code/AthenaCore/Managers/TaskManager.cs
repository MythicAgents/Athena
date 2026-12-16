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
                            this.messageManager.WriteLine("Invalid load parameters.", job.task.id, true, "error");
                            this.messageManager.CompleteJob(job.task.id);
                            break;
                        }

                        byte[] buf = Misc.Base64DecodeToByteArray(loadCommand.asm);
                        if (buf.Length == 0)
                        {
                            this.messageManager.WriteLine("Empty or invalid plugin payload.", job.task.id, true, "error");
                            this.messageManager.CompleteJob(job.task.id);
                            break;
                        }

                        if (this.assemblyManager.LoadPluginAsync(job.task.id, loadCommand.command, buf))
                        {
                            LoadTaskResponse cr = new LoadTaskResponse()
                            {
                                completed = true,
                                user_output = $"Loaded plugin {loadCommand.command}",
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
                            this.messageManager.AddTaskResponse(cr.ToJson());
                        }
                        else
                        {
                            LoadTaskResponse cr = new LoadTaskResponse()
                            {
                                completed = true,
                                status = "error",
                                user_output = $"Failed to load plugin {loadCommand.command}",
                                task_id = job.task.id,
                                commands = new List<CommandsResponse>()
                            };
                            this.messageManager.AddTaskResponse(cr.ToJson());
                        }
                    }
                    catch (Exception e)
                    {
                        this.messageManager.WriteLine($"Error loading plugin: {e.Message}", job.task.id, true, "error");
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
                            this.messageManager.WriteLine("Invalid load-assembly parameters.", job.task.id, true, "error");
                            break;
                        }

                        byte[] buf = Misc.Base64DecodeToByteArray(command.asm);
                        if (buf.Length == 0)
                        {
                            this.messageManager.WriteLine("Empty or invalid assembly payload.", job.task.id, true, "error");
                            break;
                        }

                        this.assemblyManager.LoadAssemblyAsync(job.task.id, buf);
                    }
                    catch (Exception e)
                    {
                        this.messageManager.WriteLine($"Error loading assembly: {e.Message}", job.task.id, true, "error");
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
                            this.messageManager.AddTaskResponse(new TaskResponse()
                            {
                                task_id = job.task.id,
                                user_output = "Plugin not found. Please load it.",
                                status = "error",
                                completed = true,
                            });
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
                                this.messageManager.AddTaskResponse(new TaskResponse()
                                {
                                    task_id = job.task.id,
                                    user_output = e.ToString(),
                                    status = "error",
                                    completed = true,
                                });
                            }
                            return;
                        }

                        try
                        {
                            tokenManager.RunTaskImpersonated(plug, job);
                        }
                        catch (Exception e)
                        {
                            this.messageManager.AddTaskResponse(new TaskResponse()
                            {
                                task_id = job.task.id,
                                user_output = e.ToString(),
                                status = "error",
                                completed = true,
                            });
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
                            messageManager.WriteLine(e.ToString(), response.task_id, true, "error");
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
                        messageManager.WriteLine(e.ToString(), response.task_id, true, "error");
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
                if (!this.assemblyManager.TryGetPlugin<IForwarderPlugin>(response.c2_profile, out var plugin) || plugin is null)
                {
                    continue;
                }

                tasks.Add(HandleDelegateSafeAsync(plugin, response));
            }
            await Task.WhenAll(tasks);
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
