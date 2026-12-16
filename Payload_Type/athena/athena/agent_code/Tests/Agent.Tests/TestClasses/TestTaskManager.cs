using System.Collections.Concurrent;

namespace Agent.Tests.TestClasses
{
    internal sealed class TestTaskManager : ITaskManager
    {
        public ConcurrentQueue<ServerJob> jobs { get; } = new();
        public ConcurrentQueue<(string Type, List<ServerDatagram> Responses)> ProxyResponses { get; } = new();
        public ConcurrentQueue<List<DelegateMessage>> DelegateResponses { get; } = new();
        public ConcurrentQueue<List<ServerTaskingResponse>> ServerResponses { get; } = new();
        public ConcurrentQueue<List<InteractMessage>> InteractiveResponses { get; } = new();

        public Task HandleDelegateResponses(List<DelegateMessage> responses)
        {
            DelegateResponses.Enqueue(responses);
            return Task.CompletedTask;
        }

        public Task HandleInteractiveResponses(List<InteractMessage> responses)
        {
            InteractiveResponses.Enqueue(responses);
            return Task.CompletedTask;
        }

        public Task HandleProxyResponses(string type, List<ServerDatagram> responses)
        {
            ProxyResponses.Enqueue((type, responses));
            return Task.CompletedTask;
        }

        public Task HandleServerResponses(List<ServerTaskingResponse> responses)
        {
            ServerResponses.Enqueue(responses);
            return Task.CompletedTask;
        }

        public Task StartTaskAsync(ServerJob job)
        {
            jobs.Enqueue(job);
            return Task.CompletedTask;
        }
    }
}
