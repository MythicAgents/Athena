namespace Agent.ShellInternal
{
    internal sealed class PtyUnavailableException : Exception
    {
        public PtyUnavailableException(string message) : base(message)
        {
        }

        public PtyUnavailableException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }

    internal readonly record struct ShellStartOptions(string Command, short Cols, short Rows, int TokenId);

    internal interface IShellSessionBackend : IDisposable
    {
        int ProcessId { get; }
        bool IsPty { get; }
        void Start(Action<ReadOnlySpan<byte>> onOutput, Action<int> onExited);
        void Write(ReadOnlySpan<byte> data);
        void Resize(short cols, short rows);
        int Stop();
    }
}
