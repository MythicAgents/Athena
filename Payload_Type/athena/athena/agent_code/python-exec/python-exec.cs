using System.Reflection;
using System.Text.Json.Serialization;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    internal sealed class PythonExecOutput
    {
        [JsonPropertyName("output")]
        public string Output { get; set; } = string.Empty;
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(PythonExecOutput))]
    internal partial class PythonExecJsonContext : JsonSerializerContext
    {
    }

    public class Plugin : IPlugin
    {
        public string Name => "python-exec";
        private IMessageManager messageManager { get; set; }
        private IPythonManager pythonManager { get; set; }
        private bool stdLibLoaded = false;

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
            this.pythonManager = pythonManager;
        }

        public async Task Execute(ServerJob job)
        {
            PythonExecArgs? pyArgs;
            try
            {
                pyArgs = WireJson.Deserialize<PythonExecArgs>(job.task.parameters);
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse args: {e.Message}", "invalid_arguments");
                return;
            }

            if (pyArgs is null)
            {
                messageManager.WriteError(job.task.id, "Failed to parse args.", "invalid_arguments");
                return;
            }

            if (!stdLibLoaded)
            {
                if (!LoadStdLib())
                {
                    //Mark loaded as true to allow operator to still "try" to run python scripts although it likely won't work
                    this.stdLibLoaded = true;
                    messageManager.WriteError(
                        job.task.id,
                        "Failed to initialize python environment; stdlib is unavailable. You can still try to run scripts, but you'll need to manually import required libraries with python-load.",
                        "stdlib_unavailable");
                    return;
                }
                this.stdLibLoaded = true;
            }

            try
            {
                byte[] scriptBytes = Misc.Base64DecodeToByteArray(pyArgs.file);
                string scriptContents = Misc.GetEncoding(scriptBytes).GetString(scriptBytes);
                string[] argv = Misc.SplitCommandLine(pyArgs.args);

                string output = pythonManager.ExecuteScript(scriptContents, argv);
                string evMsg = string.IsNullOrWhiteSpace(pyArgs.args)
                    ? "Executed IronPython script"
                    : $"Executed IronPython script ({pyArgs.args})";
                messageManager.WriteJson(
                    job.task.id,
                    new PythonExecOutput { Output = output ?? string.Empty },
                    PythonExecJsonContext.Default.PythonExecOutput,
                    MessageManagerExtensions.CreateEventMap("ac", evMsg));
            }
            catch (Exception e)
            {
                messageManager.WriteError(job.task.id, e.Message, "python_exec_error");
            }
        }

        private bool LoadStdLib()
        {
            byte[] libBytes = GetStdLib();

            return libBytes is null ? false : pythonManager.LoadPyLib(libBytes);
        }

        private byte[] GetStdLib()
        {
            using (Stream resFilestream = Assembly.GetExecutingAssembly().GetManifestResourceStream("python_exec.lib.zip"))
            {
                if (resFilestream == null)
                {
                    return null;
                }
                byte[] ba = new byte[resFilestream.Length];
                resFilestream.Read(ba, 0, ba.Length);
                return ba;
            }
        }
    }
}
