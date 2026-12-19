using Agent.Interfaces;
using Agent.Models;
using System.Text.Json.Serialization.Metadata;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IPlugin
    {
        public string Name => "execute-assembly";
        private readonly object _execLock = new();
        private IMessageManager messageManager { get; set; }
        private ConsoleApplicationExecutor? cae;
        private bool _isExecuting;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public Task Execute(ServerJob job)
        {
            lock (_execLock)
            {
                if (_isExecuting || (this.cae is not null && this.cae.IsRunning()))
                {
                    messageManager.WriteError(job.task.id, "Task is already running", "already_running");
                    return Task.CompletedTask;
                }
            }

            ExecuteAssemblyArgs? args;
            try
            {
                args = WireJson.Deserialize<ExecuteAssemblyArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (args is null || !args.Validate())
            {
                messageManager.WriteError(job.task.id, "Missing Assembly Bytes", "invalid_arguments");
                return Task.CompletedTask;
            }

            if (messageManager.StdIsBusy())
            {
                messageManager.WriteError(job.task.id, "Something already has StdOut captured", "stdout_busy");
                return Task.CompletedTask;
            }

            byte[] asmBytes = Misc.Base64DecodeToByteArray(args.asm);
            if (asmBytes.Length == 0)
            {
                messageManager.WriteError(job.task.id, "Invalid base64 assembly bytes.", "invalid_base64");
                return Task.CompletedTask;
            }

            StreamingErrorMessageManagerAdapter adapter;
            ConsoleApplicationExecutor executor;
            bool capturedStdOut = false;

            lock (_execLock)
            {
                if (_isExecuting || (this.cae is not null && this.cae.IsRunning()))
                {
                    messageManager.WriteError(job.task.id, "Task is already running", "already_running");
                    return Task.CompletedTask;
                }

                if (!messageManager.CaptureStdOut(job.task.id))
                {
                    messageManager.WriteError(job.task.id, "Something already has StdOut captured", "stdout_busy");
                    return Task.CompletedTask;
                }

                capturedStdOut = true;
                _isExecuting = true;
                adapter = new StreamingErrorMessageManagerAdapter(messageManager);
                executor = new ConsoleApplicationExecutor(asmBytes, Misc.SplitCommandLine(args.arguments), job.task.id, adapter);
                this.cae = executor;
            }

            try
            {
                executor.Execute();
            }
            catch (Exception e)
            {
                if (adapter.HasStreamed)
                {
                    messageManager.WriteNdJson(
                        job.task.id,
                        new ErrorOutput { Error = e.ToString(), Code = "execution_error" },
                        StructuredOutputJsonContext.Default.ErrorOutput,
                        completed: true,
                        status: "error");
                }
                else
                {
                    messageManager.WriteError(job.task.id, e.ToString(), "execution_error");
                }
            }
            finally
            {
                if (capturedStdOut)
                {
                    messageManager.ReleaseStdOut();
                }

                lock (_execLock)
                {
                    if (ReferenceEquals(this.cae, executor))
                    {
                        this.cae = null;
                    }
                    _isExecuting = false;
                }
            }

            return Task.CompletedTask;
        }

        private sealed class StreamingErrorMessageManagerAdapter : IMessageManager
        {
            private readonly IMessageManager _inner;
            private volatile bool _hasStreamed;

            public StreamingErrorMessageManagerAdapter(IMessageManager inner)
            {
                _inner = inner;
            }

            public bool HasStreamed => _hasStreamed;

            public void AddTaskResponse(ITaskResponse response) => _inner.AddTaskResponse(response);
            public void AddTaskResponse(string res) => _inner.AddTaskResponse(res);
            public void AddDelegateMessage(DelegateMessage dm) => _inner.AddDelegateMessage(dm);
            public void AddInteractMessage(InteractMessage im) => _inner.AddInteractMessage(im);
            public void AddDatagram(DatagramSource source, ServerDatagram dg) => _inner.AddDatagram(source, dg);
            public void Write(string? output, string task_id, bool completed, string status) => _inner.Write(output, task_id, completed, status);
            public void Write(string? output, string task_id, bool completed) => _inner.Write(output, task_id, completed);
            public void WriteLine(string? output, string task_id, bool completed, string status) => _inner.WriteLine(output, task_id, completed, status);
            public void WriteLine(string? output, string task_id, bool completed) => _inner.WriteLine(output, task_id, completed);
            public void WriteRawJson(string task_id, string json, bool completed = true, string status = "") => _inner.WriteRawJson(task_id, json, completed, status);
            public void WriteJson<T>(string task_id, T payload, JsonTypeInfo<T> typeInfo, bool completed = true, string status = "") => _inner.WriteJson(task_id, payload, typeInfo, completed, status);

            public void WriteRawNdJson(string task_id, string jsonLine, bool completed = false, string status = "")
            {
                _hasStreamed = true;
                _inner.WriteRawNdJson(task_id, jsonLine, completed, status);
            }

            public void WriteNdJson<T>(string task_id, T record, JsonTypeInfo<T> typeInfo, bool completed = false, string status = "")
            {
                _hasStreamed = true;
                _inner.WriteNdJson(task_id, record, typeInfo, completed, status);
            }

            public void WriteComplete(string task_id, string status = "") => _inner.WriteComplete(task_id, status);

            public void WriteError(string task_id, string error, string? code = null, bool completed = true)
            {
                if (_hasStreamed)
                {
                    _inner.WriteNdJson(
                        task_id,
                        new ErrorOutput { Error = error ?? string.Empty, Code = code },
                        StructuredOutputJsonContext.Default.ErrorOutput,
                        completed: completed,
                        status: "error");
                    return;
                }

                _inner.WriteError(task_id, error, code, completed);
            }

            public void AddKeystroke(string window_title, string task_id, string key) => _inner.AddKeystroke(window_title, task_id, key);
            public void AddJob(ServerJob job) => _inner.AddJob(job);
            public Dictionary<string, ServerJob> GetJobs() => _inner.GetJobs();
            public bool TryGetJob(string task_id, out ServerJob job) => _inner.TryGetJob(task_id, out job);
            public void CompleteJob(string task_id) => _inner.CompleteJob(task_id);
            public string GetAgentResponseString() => _inner.GetAgentResponseString();
            public bool HasResponses() => _inner.HasResponses();
            public bool CaptureStdOut(string task_id) => _inner.CaptureStdOut(task_id);
            public bool ReleaseStdOut() => _inner.ReleaseStdOut();
            public bool StdIsBusy() => _inner.StdIsBusy();
            public Task<string> GetStdOut() => _inner.GetStdOut();
        }
    }
}
