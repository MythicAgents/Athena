using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;

namespace Agent
{
    internal sealed class KillProcessResult
    {
        [JsonPropertyName("pid")]
        public int Pid { get; set; }

        [JsonPropertyName("killed")]
        public bool Killed { get; set; }

        [JsonPropertyName("tree")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Tree { get; set; }

        [JsonPropertyName("error")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
    }

    internal sealed class KillByNameOutput
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("matched")]
        public int Matched { get; set; }

        [JsonPropertyName("killed")]
        public int Killed { get; set; }

        [JsonPropertyName("results")]
        public List<KillProcessResult> Results { get; set; } = new();
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(KillProcessResult))]
    [JsonSerializable(typeof(KillByNameOutput))]
    internal partial class KillJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "kill";
        private IMessageManager messageManager { get; set; }
        private ITokenManager tokenManager { get; set; }
        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.tokenManager = tokenManager;
        }
        public async Task Execute(ServerJob job)
        {
            KillArgs? args;
            try
            {
                args = WireJson.Deserialize<KillArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse arguments: {e.Message}", "invalid_arguments");
                return;
            }

            if (args is null || (args.id < 1 && string.IsNullOrEmpty(args.name)))
            {
                messageManager.WriteError(job.task.id, "No ID or name specified.", "invalid_arguments");
                return;
            }

            if (args.id > 0)
            {
                await KillById(args, job.task.id);
            }
            else
            {
                await KillByName(args.name, args.tree, job.task.id);
            }
        }

        public Task KillByName(string name, string task_id) => KillByName(name, false, task_id);

        public Task KillByName(string name, bool tree, string task_id)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (Exception e)
            {
                messageManager.WriteError(task_id, e.Message, "kill_error");
                return Task.CompletedTask;
            }

            if (processes.Length == 0)
            {
                messageManager.WriteJson(
                    task_id,
                    new KillByNameOutput
                    {
                        Name = name,
                        Matched = 0,
                        Killed = 0,
                        Results = new List<KillProcessResult>(),
                    },
                    KillJsonContext.Default.KillByNameOutput);
                return Task.CompletedTask;
            }

            var results = new ConcurrentBag<KillProcessResult>();
            Parallel.ForEach(processes, proc =>
            {
                using (proc)
                {
                    int pid = proc.Id;
                    try
                    {
                        proc.Kill(tree);
                        proc.WaitForExit();
                        results.Add(new KillProcessResult
                        {
                            Pid = pid,
                            Killed = true,
                            Tree = tree,
                        });
                    }
                    catch (Exception e)
                    {
                        results.Add(new KillProcessResult
                        {
                            Pid = pid,
                            Killed = false,
                            Tree = tree,
                            Error = e.Message,
                        });
                    }
                }
            });

            var resultList = results.OrderBy(r => r.Pid).ToList();
            int killedCount = resultList.Count(r => r.Killed);
            Dictionary<string, string>? eventMap = killedCount > 0
                ? MessageManagerExtensions.CreateEventMap(
                    "ac",
                    $"Killed process '{name}' ({killedCount} instance(s))" + (tree ? " (tree)" : string.Empty))
                : null;
            messageManager.WriteJson(
                task_id,
                new KillByNameOutput
                {
                    Name = name,
                    Matched = processes.Length,
                    Killed = killedCount,
                    Results = resultList,
                },
                KillJsonContext.Default.KillByNameOutput,
                eventMap);

            return Task.CompletedTask;
        }

        public async Task KillById(KillArgs args, string task_id)
        {
            try
            {
                using var proc = Process.GetProcessById(args.id);
                proc.Kill(args.tree);
                await proc.WaitForExitAsync();

                messageManager.WriteJson(
                    task_id,
                    new KillProcessResult
                    {
                        Pid = proc.Id,
                        Killed = true,
                        Tree = args.tree,
                    },
                    KillJsonContext.Default.KillProcessResult,
                    MessageManagerExtensions.CreateEventMap(
                        "ac",
                        $"Killed PID {proc.Id}" + (args.tree ? " (tree)" : string.Empty)));
            }
            catch (Exception e)
            {
                messageManager.WriteError(task_id, e.Message, "kill_error");
            }
        }
    }
}
