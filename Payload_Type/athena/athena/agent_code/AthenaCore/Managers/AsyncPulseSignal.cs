namespace Agent.Managers
{
    /// <summary>
    /// Thread-safe async pulse notification with double-checked wakeup to prevent lost signals.
    /// </summary>
    internal sealed class AsyncPulseSignal
    {
        private readonly object _lock = new();
        private TaskCompletionSource<bool> _signal = CreateSignal();

        public void Pulse()
        {
            TaskCompletionSource<bool> toComplete;
            lock (_lock)
            {
                toComplete = _signal;
                _signal = CreateSignal();
            }

            toComplete.TrySetResult(true);
        }

        public async Task WaitAsync(TimeSpan timeout, Func<bool> hasWork, CancellationToken cancellationToken)
        {
            if (timeout <= TimeSpan.Zero || hasWork())
            {
                return;
            }

            Task signalTask;
            lock (_lock)
            {
                signalTask = _signal.Task;
            }

            if (hasWork())
            {
                return;
            }

            try
            {
                await signalTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        private static TaskCompletionSource<bool> CreateSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
