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

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(CoffOutput))]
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
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);

                if (!Resolver.TryResolveFuncs(K32Funcs, "k32", out var err))
                {
                    messageManager.WriteError(job.task.id, err, "resolve_error");
                    return;
                }

                using BofRunner br = new BofRunner(args);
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

                BofRunnerOutput bro = await Task.Run(() => br.RunBof(0));
                string fnName = args.TryGetValue("functionName", out var rawFn) && !string.IsNullOrEmpty(rawFn)
                    ? rawFn
                    : "go";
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
    }
}
