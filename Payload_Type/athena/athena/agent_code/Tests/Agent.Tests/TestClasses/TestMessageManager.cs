using System.Collections.Concurrent;

namespace Agent.Tests.TestClasses
{
    internal sealed class TestMessageManager : IMessageManager
    {
        private readonly object _responsesLock = new();
        public List<string> taskResponses { get; } = new();
        public List<InteractMessage> interactMessages { get; } = new();
        public ConcurrentDictionary<string, ServerJob> activeJobs { get; } = new();
        public AutoResetEvent hasResponse { get; } = new(false);

        public void AddDatagram(DatagramSource source, ServerDatagram dg)
        {
            hasResponse.Set();
        }

        public void AddDelegateMessage(DelegateMessage dm)
        {
            hasResponse.Set();
        }

        public void AddInteractMessage(InteractMessage im)
        {
            lock (_responsesLock)
            {
                interactMessages.Add(im);
            }

            hasResponse.Set();
        }

        public void AddJob(ServerJob job)
        {
            activeJobs[job.task.id] = job;
        }

        public void AddKeystroke(string window_title, string task_id, string key)
        {
            hasResponse.Set();
        }

        public void AddTaskResponse(ITaskResponse res)
        {
            ArgumentNullException.ThrowIfNull(res);
            AddTaskResponse(res.ToJson());
        }

        public void AddTaskResponse(string res)
        {
            lock (_responsesLock)
            {
                taskResponses.Add(res);
            }

            hasResponse.Set();
        }

        public bool CaptureStdOut(string task_id) => true;

        public void CompleteJob(string task_id)
        {
            activeJobs.TryRemove(task_id, out _);
        }

        public string GetAgentResponseString() => string.Empty;

        public Dictionary<string, ServerJob> GetJobs() =>
            activeJobs.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        public Task<string> GetStdOut() => Task.FromResult(string.Empty);

        public bool HasResponses()
        {
            lock (_responsesLock)
            {
                return taskResponses.Count > 0;
            }
        }

        public bool ReleaseStdOut() => true;

        public bool StdIsBusy() => false;

        public bool TryGetJob(string task_id, out ServerJob job)
        {
            return activeJobs.TryGetValue(task_id, out job!);
        }

        public void Write(string? output, string task_id, bool completed, string status)
        {
            AddTaskResponse(new TaskResponse
            {
                user_output = output ?? string.Empty,
                completed = completed,
                status = status,
                task_id = task_id
            }.ToJson());
        }

        public void Write(string? output, string task_id, bool completed)
        {
            Write(output, task_id, completed, string.Empty);
        }

        public void WriteLine(string? output, string task_id, bool completed, string status)
        {
            AddTaskResponse(new TaskResponse
            {
                user_output = output ?? string.Empty,
                completed = completed,
                status = status,
                task_id = task_id
            }.ToJson());
        }

        public void WriteLine(string? output, string task_id, bool completed)
        {
            WriteLine(output, task_id, completed, string.Empty);
        }

        public string GetRecentOutput()
        {
            lock (_responsesLock)
            {
                if (taskResponses.Count == 0)
                {
                    throw new InvalidOperationException("No task responses have been recorded.");
                }

                return taskResponses[^1];
            }
        }
    }
}
