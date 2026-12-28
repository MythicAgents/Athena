using System.Reflection;
using System.Runtime.Loader;
using Agent.Interfaces;
using Agent.Utilities;
using Agent.Models;

public class ConsoleApplicationExecutor
{
    private readonly ExecuteAssemblyContext alc = new ExecuteAssemblyContext(Misc.RandomString(10));
    private readonly byte[] asmBytes;
    private readonly string[] args;
    private readonly string task_id;
    private readonly IMessageManager? messageManager;
    private volatile bool running = false;
    public ConsoleApplicationExecutor(byte[] asmBytes, string[] args, string task_id, IMessageManager messageManager)
    {
        this.messageManager = messageManager;
        this.asmBytes = asmBytes;
        this.args = args;
        this.task_id = task_id;
    }
    public void Execute()
    {
        if (messageManager is null)
        {
            return;
        }

        running = true;
        bool completedSent = false;
        try
        {
            using (var redirector = new ConsoleWriter())
            {
                redirector.WriteEvent += consoleWriter_WriteEvent;
                redirector.WriteLineEvent += consoleWriter_WriteLineEvent;
                try
                {
                    using var ms = new MemoryStream(this.asmBytes);
                    Assembly assembly = alc.LoadFromStream(ms);
                    if (assembly is null)
                    {
                        messageManager.WriteError(this.task_id, "Failed to find assembly.", "assembly_load_failed");
                        completedSent = true;
                        return;
                    }

                    if (assembly.EntryPoint is null)
                    {
                        messageManager.WriteError(this.task_id, "Failed to find entrypoint.", "entrypoint_not_found");
                        completedSent = true;
                        return;
                    }

                    var parameters = assembly.EntryPoint.GetParameters();
                    object?[]? invokeArgs = parameters.Length == 0 ? null : new object?[] { this.args };
                    string asmLabel = assembly.GetName().Name ?? "assembly";
                    assembly.EntryPoint.Invoke(null, invokeArgs);
                    messageManager.WriteEvent(this.task_id, "ac", $"Assembly.Load {asmLabel}");
                }
                catch (Exception e)
                {
                    messageManager.WriteError(this.task_id, e.ToString(), "execution_error");
                    completedSent = true;
                }
                finally
                {
                    redirector.WriteEvent -= consoleWriter_WriteEvent;
                    redirector.WriteLineEvent -= consoleWriter_WriteLineEvent;
                }
            }

            if (!completedSent)
            {
                messageManager.WriteComplete(this.task_id);
            }
        }
        catch (Exception e)
        {
            if (!completedSent)
            {
                messageManager.WriteError(this.task_id, e.ToString(), "execution_error");
            }
        }
        finally
        {
            running = false;
            try
            {
                alc.Unload();
            }
            catch
            {
            }
        }
    }

    private void consoleWriter_WriteLineEvent(object? sender, ConsoleWriterEventArgs e)
    {
        if (messageManager is null)
        {
            return;
        }

        messageManager.WriteNdJson(
            this.task_id,
            new StreamOutputChunk
            {
                Stream = "stdout",
                Text = (e.Value ?? string.Empty) + Environment.NewLine,
            },
            StructuredOutputJsonContext.Default.StreamOutputChunk);
    }

    private void consoleWriter_WriteEvent(object? sender, ConsoleWriterEventArgs e)
    {
        if (messageManager is null)
        {
            return;
        }

        messageManager.WriteNdJson(
            this.task_id,
            new StreamOutputChunk
            {
                Stream = "stdout",
                Text = e.Value ?? string.Empty,
            },
            StructuredOutputJsonContext.Default.StreamOutputChunk);
    }

    public bool IsRunning()
    {
        return running;
    }
}