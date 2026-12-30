using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using Invoker.Dynamic;

namespace Agent
{
    internal sealed class CoffOutput
    {
        [JsonPropertyName("output")]
        public string Output { get; set; } = string.Empty;

        [JsonPropertyName("exit_code")]
        public int ExitCode { get; set; }

        [JsonPropertyName("success")]
        public bool Success { get; set; }
    }

    internal sealed class CoffAsyncEventOutput
    {
        [JsonPropertyName("event")]
        public string Event { get; set; } = string.Empty;

        [JsonPropertyName("function")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Function { get; set; }

        [JsonPropertyName("async")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Async { get; set; }

        [JsonPropertyName("output")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Output { get; set; }

        [JsonPropertyName("exit_code")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ExitCode { get; set; }

        [JsonPropertyName("cancelled")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Cancelled { get; set; }

        [JsonPropertyName("success")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Success { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CoffOutput))]
    [JsonSerializable(typeof(CoffAsyncEventOutput))]
    internal partial class CoffJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        private static readonly List<string> K32Funcs = new()
        {
            "va",
            "vf",
            "gph",
            "ha",
            "hf",
            "ll",
            "gpa",
            "ct",
            "gect",
            "wfso",
            "vp",
            "ch",
        };

        public string Name => "coff";
        private IMessageManager messageManager { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }
        public async Task Execute(ServerJob job)
        {
            job.started = true;
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);

                if (!Resolver.TryResolveFuncs(K32Funcs, "k32", out var err))
                {
                    messageManager.WriteError(job.task.id, err, "resolve_error");
                    return;
                }

                Action? onWakeup = null;
                using BofRunner br = new BofRunner(args, () => onWakeup?.Invoke());
                if (!br.TryInit(out var initErr))
                {
                    messageManager.WriteError(job.task.id, initErr, "bof_init_error");
                    return;
                }

                if (!br.TryLoadBof(out var loadErr))
                {
                    messageManager.WriteError(job.task.id, loadErr, "bof_load_error");
                    return;
                }

                string fnName = args.TryGetValue("functionName", out var rawFn) && !string.IsNullOrEmpty(rawFn)
                    ? rawFn
                    : "go";

                if (br.IsAsync)
                {
                    await ExecuteAsyncCoff(job, br, fnName, handler => onWakeup = handler);
                    return;
                }

                BofRunnerOutput bro = await Task.Run(() => br.RunBof(0, job.cancellationtokensource.Token));
                messageManager.WriteJson(
                    job.task.id,
                    new CoffOutput
                    {
                        Output = bro.Output ?? string.Empty,
                        ExitCode = bro.ExitCode,
                        Success = bro.ExitCode == 0,
                    },
                    CoffJsonContext.Default.CoffOutput,
                    MessageManagerExtensions.CreateEventMap("ac", $"Executed COFF ({fnName}, exit={bro.ExitCode})"));
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.ToString(), "bof_execution_error");
            }
        }

        private async Task ExecuteAsyncCoff(ServerJob job, BofRunner br, string fnName, Action<Action> registerWakeup)
        {
            object emitLock = new();
            bool startedEmitted = false;
            string taskId = job.task.id;

            void EnsureStartedEmittedLocked()
            {
                if (startedEmitted)
                {
                    return;
                }

                startedEmitted = true;
                messageManager.WriteNdJson(
                    taskId,
                    new CoffAsyncEventOutput { Event = "started", Function = fnName, Async = true },
                    CoffJsonContext.Default.CoffAsyncEventOutput,
                    MessageManagerExtensions.CreateEventMap("ac", $"Started async COFF ({fnName})"));
            }

            void EmitChunk(string chunk)
            {
                if (string.IsNullOrEmpty(chunk))
                {
                    return;
                }

                lock (emitLock)
                {
                    EnsureStartedEmittedLocked();
                    messageManager.WriteNdJson(
                        taskId,
                        new CoffAsyncEventOutput { Event = "output", Output = chunk },
                        CoffJsonContext.Default.CoffAsyncEventOutput);
                }
            }

            registerWakeup(() =>
            {
                // FlushPendingOutput drains and emits under the runner's output lock,
                // so this cannot interleave with the runner's own flush and emit
                // newer output before an older drained chunk.
                br.FlushPendingOutput(EmitChunk);

                messageManager.RequestWakeup();
            });

            BofRunnerOutput bro = await br.RunBofAsync(
                EmitChunk,
                () =>
                {
                    lock (emitLock)
                    {
                        EnsureStartedEmittedLocked();
                    }
                },
                job.cancellationtokensource.Token);

            if (bro.StartFailed)
            {
                messageManager.WriteError(taskId, bro.Output, "bof_execution_error");
                return;
            }

            messageManager.WriteNdJson(
                taskId,
                new CoffAsyncEventOutput
                {
                    Event = "completed",
                    ExitCode = bro.ExitCode,
                    Cancelled = bro.Cancelled,
                    Success = bro.ExitCode == 0 || bro.Cancelled,
                },
                CoffJsonContext.Default.CoffAsyncEventOutput,
                MessageManagerExtensions.CreateEventMap("ac", $"Completed async COFF ({fnName}, exit={bro.ExitCode})"),
                completed: true);
        }
    }
}
