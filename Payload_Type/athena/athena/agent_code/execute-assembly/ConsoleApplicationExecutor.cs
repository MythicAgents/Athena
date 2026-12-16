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
                        messageManager.WriteLine("Failed to find assembly.", this.task_id, true, "error");
                        completedSent = true;
                        return;
                    }

                    if (assembly.EntryPoint is null)
                    {
                        messageManager.WriteLine("Failed to find entrypoint.", this.task_id, true, "error");
                        completedSent = true;
                        return;
                    }

                    var parameters = assembly.EntryPoint.GetParameters();
                    object?[]? invokeArgs = parameters.Length == 0 ? null : new object?[] { this.args };
                    assembly.EntryPoint.Invoke(null, invokeArgs);
                }
                catch (Exception e)
                {
                    messageManager.WriteLine(e.ToString(), this.task_id, true, "error");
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
                messageManager.Write(string.Empty, this.task_id, true);
            }
        }
        catch (Exception e)
        {
            if (!completedSent)
            {
                messageManager.WriteLine(e.ToString(), this.task_id, true, "error");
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
        if(messageManager is null){
            return;
        }

        messageManager.WriteLine(e.Value, this.task_id, false);
    }

    private void consoleWriter_WriteEvent(object? sender, ConsoleWriterEventArgs e)
    {
        if(messageManager is null){
            return;
        }
        messageManager.Write(e.Value, this.task_id, false);
    }

    public bool IsRunning()
    {
        return running;
    }
}