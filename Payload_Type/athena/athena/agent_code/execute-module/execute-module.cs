using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using execute_module;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace Agent
{
    public class Plugin : IFilePlugin
    {
        public string Name => "execute-module";
        private IMessageManager messageManager { get; set; }
        private ITokenManager tokenManager { get; set; }
        private IAgentConfig config { get; set; }
        private AssemblyLoadContext assemblyLoadContext = new AssemblyLoadContext(Misc.RandomString(10));
        //Name, Module
        private ConcurrentDictionary<string, ExecModuleArgs> module_tasks = new ConcurrentDictionary<string, ExecModuleArgs>();
        private ConcurrentDictionary<string, AthenaModule> modules = new ConcurrentDictionary<string, AthenaModule>();
        private ConcurrentDictionary<string, ServerUploadJob> uploadJobs { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
            this.config = config;
            uploadJobs = new ConcurrentDictionary<string, ServerUploadJob>();
        }

        public async Task Execute(ServerJob job)
        {
            ExecModuleArgs? args;
            try
            {
                args = JsonSerializer.Deserialize<ExecModuleArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    user_output = $"Failed to parse args: {e.Message}",
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                return;
            }

            if (args is null || string.IsNullOrEmpty(args.name))
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    user_output = "failed to parse args.",
                    completed = true,
                    task_id = job.task.id
                }.ToJson());
                return;
            }

            //The operator indicated that the module has already been loaded
            if (string.IsNullOrEmpty(args.file))
            {
                this.module_tasks[job.task.id] = args;
                if (!this.modules.ContainsKey(args.name))
                {
                    this.module_tasks.TryRemove(job.task.id, out _);
                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        status = "error",
                        user_output = "Module not loaded.",
                        completed = true,
                        task_id = job.task.id
                    }.ToJson());
                    return;
                }

                if (!await this.ExecuteModule(args.name, job.task.id))
                {
                    this.module_tasks.TryRemove(job.task.id, out _);
                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        status = "error",
                        user_output = "Failed to execute module.",
                        completed = true,
                        task_id = job.task.id
                    }.ToJson());
                    return;
                }

                this.module_tasks.TryRemove(job.task.id, out _);
            }
            //Start new module loading process
            else
            {
                AthenaModule mod = new AthenaModule()
                {
                    name = args.name,
                    entrypoint = args.entrypoint,
                };

                this.modules[args.name] = mod;
                this.module_tasks[job.task.id] = args;

                ServerUploadJob uploadJob = new ServerUploadJob(job, config.chunk_size);
                uploadJob.file_id = args.file;
                uploadJob.chunk_num = 1;

                if (!uploadJobs.TryAdd(job.task.id, uploadJob))
                {
                    this.module_tasks.TryRemove(job.task.id, out _);
                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        status = "error",
                        user_output = "failed to add job to tracker",
                        completed = true,
                        task_id = job.task.id
                    }.ToJson());
                    return;
                }

                messageManager.AddTaskResponse(new UploadTaskResponse
                {
                    task_id = job.task.id,
                    upload = new UploadTaskResponseData
                    {
                        chunk_size = uploadJob.chunk_size,
                        chunk_num = uploadJob.chunk_num,
                        file_id = uploadJob.file_id,
                        full_path = string.Empty,
                    },
                    user_output = string.Empty
                }.ToJson());
            }
        }

        public async Task HandleNextMessage(ServerTaskingResponse response)
        {
            ServerUploadJob uploadJob = this.GetJob(response.task_id);

            //Did we get an upload job
            if (uploadJob is null)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "Failed to get job",
                }.ToJson());
                return;
            }

            //Did user request cancellation of the job?
            if (uploadJob.cancellationtokensource.IsCancellationRequested)
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "Cancellation Requested",
                }.ToJson());
                this.CompleteUploadJob(response.task_id);
                return;
            }

            //Update the chunks required for the upload
            if (uploadJob.total_chunks == 0)
            {
                if (response.total_chunks == 0)
                {
                    messageManager.AddTaskResponse(new TaskResponse
                    {
                        status = "error",
                        completed = true,
                        task_id = response.task_id,
                        user_output = "Failed to get number of chunks",
                    }.ToJson());
                    return;
                }

                uploadJob.total_chunks = response.total_chunks; //Set the number of chunks provided to us from the server
            }

            //Did we get chunk data?
            if (String.IsNullOrEmpty(response.chunk_data)) //Handle our current chunk
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "No chunk data received.",

                }.ToJson());
                return;
            }

            if (!this.module_tasks.TryGetValue(uploadJob.task.id, out var moduleArgs))
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "Failed to find module task metadata.",
                }.ToJson());
                this.CompleteUploadJob(response.task_id);
                return;
            }

            string module_name = moduleArgs.name;

            //Write the chunk data to our stream
            byte[] decodedChunk = Misc.Base64DecodeToByteArray(response.chunk_data);
            if (decodedChunk.Length == 0 || !this.HandleNextChunk(decodedChunk, module_name))
            {
                messageManager.AddTaskResponse(new TaskResponse
                {
                    status = "error",
                    completed = true,
                    task_id = response.task_id,
                    user_output = "Failed to process message.",
                }.ToJson());
                this.CompleteUploadJob(response.task_id);
                return;
            }

            //Increment chunk number for tracking
            uploadJob.chunk_num++;

            //Prepare response to Mythic
            UploadTaskResponse ur = new UploadTaskResponse()
            {
                task_id = response.task_id,
                status = $"Processed {uploadJob.chunk_num}/{uploadJob.total_chunks}",
                upload = new UploadTaskResponseData
                {
                    chunk_num = uploadJob.chunk_num,
                    file_id = uploadJob.file_id,
                    chunk_size = uploadJob.chunk_size,
                    full_path = uploadJob.path
                }
            };

            //Check if we're done
            if (response.chunk_num == uploadJob.total_chunks)
            {
                ur = new UploadTaskResponse()
                {
                    task_id = response.task_id,
                    upload = new UploadTaskResponseData
                    {
                        file_id = uploadJob.file_id,
                        full_path = uploadJob.path,
                    },
                    completed = true
                };
                await this.ExecuteModule(module_name, response.task_id);
                this.CompleteUploadJob(response.task_id);
            }

            //Return response
            messageManager.AddTaskResponse(ur.ToJson());
        }
        private bool HandleNextChunk(byte[] bytes, string module_name)
        {
            if (!this.modules.TryGetValue(module_name, out var mod) || mod is null)
            {
                return false;
            }
            lock (mod.fContent)
            {
                mod.fContent.AddRange(bytes);
            }
            return true;
        }

        private ServerUploadJob? GetJob(string task_id)
        {
            return this.uploadJobs.TryGetValue(task_id, out var job) ? job : null;
        }

        private Task<bool> ExecuteModule(string module_name, string task_id)
        {
            if (!this.modules.TryGetValue(module_name, out var mod) || mod is null)
            {
                return Task.FromResult(false);
            }

            try
            {
                if (mod.asm is null)
                {
                    byte[] contentBytes;
                    lock (mod.fContent)
                    {
                        if (mod.fContent.Count == 0)
                        {
                            return Task.FromResult(false);
                        }
                        contentBytes = mod.fContent.ToArray();
                    }
                    using var ms = new MemoryStream(contentBytes);
                    mod.asm = assemblyLoadContext.LoadFromStream(ms);
                }

                MethodInfo? method = FindMethodInNamespace(mod.asm, mod.entrypoint);

                if (method is null)
                {
                    return Task.FromResult(false);
                }

                if (!module_tasks.TryGetValue(task_id, out var taskArgs))
                {
                    return Task.FromResult(false);
                }

                method.Invoke(null, new object[] { task_id, taskArgs.GetArgs(), messageManager });
                return Task.FromResult(true);
            }
            catch (Exception e)
            {
                messageManager.WriteLine(e.ToString(), task_id, true, "error");
            }

            return Task.FromResult(false);
        }

        /// <summary>
        /// Complete and remove the upload job from our tracker
        /// </summary>
        /// <param name="task_id">The task ID of the upload job to complete</param>
        private void CompleteUploadJob(string task_id)
        {
            uploadJobs.TryRemove(task_id, out _);
            module_tasks.TryRemove(task_id, out _);
            this.messageManager.CompleteJob(task_id);
        }

        private static MethodInfo? FindMethodInNamespace(Assembly assembly, string  methodName)
        {
            // Search for the method in all types
            MethodInfo? targetMethod = null;

            foreach (Type type in assembly.GetTypes())
            {
                foreach(var method in type.GetMethods())
                {
                    if (method.Name.Contains(methodName))
                    {
                        return type.GetMethod(method.Name, BindingFlags.Public | BindingFlags.Static);
                    }
                }
                targetMethod = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static);

                //// Check if the method exists and matches the desired signature
                //if (targetMethod != null)
                //{
                //    return targetMethod;
                //}
            }
            return null;
        }
    }
}
