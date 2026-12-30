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
        private sealed class RefCountedGate
        {
            public SemaphoreSlim Semaphore { get; } = new SemaphoreSlim(1, 1);
            public int RefCount;
        }

        private readonly ConcurrentDictionary<string, SemaphoreSlim> proxyDispatchGates = new();
        private readonly object fileTaskGatesLock = new();
        private readonly Dictionary<string, RefCountedGate> fileTaskGates = new();
        private IProfileController? _profileController;

        public TaskManager(ILogger logger, IAssemblyManager assemblyManager, IMessageManager messageManager, ITokenManager tokenManager)
        {
            this.logger = logger;
            this.assemblyManager = assemblyManager;
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
        }

        public void RegisterProfileController(IProfileController controller)
        {
            ArgumentNullException.ThrowIfNull(controller);
            _profileController = controller;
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

                        if (this.assemblyManager.LoadPlugin(loadCommand.command, buf, out string? loadError))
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

                        if (this.assemblyManager.LoadAssembly(buf, out string? loadError, out string? errorCode))
                        {
                            this.messageManager.WriteJson(
                                job.task.id,
                                new LoadAssemblyResultOutput { Loaded = true },
                                StructuredOutputJsonContext.Default.LoadAssemblyResultOutput);
                        }
                        else
                        {
                            this.messageManager.WriteError(
                                job.task.id,
                                string.IsNullOrWhiteSpace(loadError) ? "Failed to load assembly." : loadError,
                                errorCode ?? "load_error");
                        }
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
                case "list-profiles":
                    HandleListProfiles(job);
                    break;
                case "switch-profile":
                    HandleSwitchProfile(job);
                    break;
                default:
                    _ = Task.Run(async () =>
                    {
                        if (!this.assemblyManager.TryGetPlugin(job.task.command, out IPlugin? plug))
                        {
                            this.messageManager.WriteError(job.task.id, "Plugin not found. Please load it.", "plugin_not_found");
                            return;
                        }

                        if (job.task.token <= 0)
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
                            await tokenManager.RunTaskImpersonatedAsync(plug, job).ConfigureAwait(false);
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

        private void HandleListProfiles(ServerJob job)
        {
            if (_profileController is null)
            {
                this.messageManager.WriteError(job.task.id, "Profile controller is not available.", "profile_controller_unavailable");
                return;
            }

            List<ProfileStatusOutput> profiles = _profileController.GetProfiles().ToList();
            this.messageManager.WriteJson(job.task.id, profiles, StructuredOutputJsonContext.Default.ListProfileStatusOutput);
        }

        private void HandleSwitchProfile(ServerJob job)
        {
            if (_profileController is null)
            {
                this.messageManager.WriteError(job.task.id, "Profile controller is not available.", "profile_controller_unavailable");
                return;
            }

            string selector = ExtractProfileSelector(job.task.parameters);
            ProfileSwitchDecision decision = _profileController.PrepareProfileSwitch(selector);
            if (!decision.Success)
            {
                this.messageManager.WriteError(
                    job.task.id,
                    decision.Error ?? "Failed to switch profile.",
                    decision.ErrorCode ?? "switch_profile_error");
                return;
            }

            // Stop the outgoing beacon before enqueuing the response: duplex profiles
            // (websocket/smb/tcp) have their WaitForResponsesAsync woken by WriteJson,
            // which would otherwise drain the ProfileSwitchOutput onto the outgoing
            // profile or strand it in its pending payload when the stop lands.
            decision.ProfileToStop?.StopBeacon();
            this.messageManager.WriteJson(job.task.id, decision.Output!, StructuredOutputJsonContext.Default.ProfileSwitchOutput);
        }

        private static string ExtractProfileSelector(string? rawParameters)
        {
            if (string.IsNullOrWhiteSpace(rawParameters))
            {
                return string.Empty;
            }

            string trimmed = rawParameters.Trim();
            if (!trimmed.StartsWith('{'))
            {
                return trimmed;
            }

            Dictionary<string, string> args = Misc.ConvertJsonStringToDict(trimmed);
            if (args.TryGetValue("profile", out string? profile) && !string.IsNullOrWhiteSpace(profile))
            {
                return profile;
            }

            if (args.TryGetValue("index", out string? index) && !string.IsNullOrWhiteSpace(index))
            {
                return index;
            }

            return args.TryGetValue("name", out string? name) ? name : string.Empty;
        }
        public async Task HandleServerResponses(List<ServerTaskingResponse> responses)
        {
            if (responses is null || responses.Count == 0)
            {
                return;
            }

            var groupedByTask = new Dictionary<string, List<ServerTaskingResponse>>();
            foreach (var response in responses)
            {
                if (response is null || string.IsNullOrEmpty(response.task_id))
                {
                    continue;
                }

                if (!groupedByTask.TryGetValue(response.task_id, out var batch))
                {
                    batch = new List<ServerTaskingResponse>();
                    groupedByTask[response.task_id] = batch;
                }

                batch.Add(response);
            }

            var tasks = new List<Task>(groupedByTask.Count);
            foreach (var kvp in groupedByTask)
            {
                string taskId = kvp.Key;
                List<ServerTaskingResponse> taskResponses = kvp.Value;
                tasks.Add(Task.Run(() => HandleFileTaskResponsesSerializedAsync(taskId, taskResponses)));
            }

            await Task.WhenAll(tasks);
        }

        private async Task HandleFileTaskResponsesSerializedAsync(string taskId, List<ServerTaskingResponse> taskResponses)
        {
            RefCountedGate gate = AcquireFileTaskGate(taskId);
            await gate.Semaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var response in taskResponses)
                {
                    if (!this.messageManager.TryGetJob(response.task_id, out ServerJob? job)
                        || !this.assemblyManager.TryGetPlugin<IFilePlugin>(job.task.command, out var plugin))
                    {
                        continue;
                    }

                    try
                    {
                        if (job.task.token > 0)
                        {
                            await tokenManager.HandleFilePluginImpersonatedAsync(plugin, job, response).ConfigureAwait(false);
                        }
                        else
                        {
                            await plugin.HandleNextMessage(response).ConfigureAwait(false);
                        }
                    }
                    catch (Exception e)
                    {
                        messageManager.WriteError(response.task_id, e.ToString(), "file_plugin_error");
                    }
                }
            }
            finally
            {
                gate.Semaphore.Release();
                ReleaseFileTaskGate(taskId, gate);
            }
        }

        private RefCountedGate AcquireFileTaskGate(string taskId)
        {
            lock (this.fileTaskGatesLock)
            {
                if (!this.fileTaskGates.TryGetValue(taskId, out RefCountedGate? gate))
                {
                    gate = new RefCountedGate();
                    this.fileTaskGates[taskId] = gate;
                }

                gate.RefCount++;
                return gate;
            }
        }

        private void ReleaseFileTaskGate(string taskId, RefCountedGate gate)
        {
            bool shouldDispose = false;
            lock (this.fileTaskGatesLock)
            {
                if (--gate.RefCount == 0)
                {
                    this.fileTaskGates.Remove(taskId);
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                gate.Semaphore.Dispose();
            }
        }
        public async Task HandleProxyResponses(string type, List<ServerDatagram> responses)
        {
            if (responses is null || responses.Count == 0 || !this.assemblyManager.TryGetPlugin<IProxyPlugin>(type, out var plugin))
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
                if (!this.assemblyManager.TryGetPlugin<IForwarderPlugin>(response.c2_profile, out var plugin))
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
                if (!this.messageManager.TryGetJob(response.task_id, out ServerJob? job)
                    || !this.assemblyManager.TryGetPlugin<IInteractivePlugin>(job.task.command, out var plugin))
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
