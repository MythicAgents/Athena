using System.Net.Sockets;
using System.Net;

namespace portfwd
{
    public class TcpForwarderSlim
    {
        private readonly Socket _mainSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        private readonly CancellationTokenSource? cts;

        public TcpForwarderSlim() : this(createCts: true)
        {
        }

        private TcpForwarderSlim(bool createCts)
        {
            cts = createCts ? new CancellationTokenSource() : null;
        }

        public void Bind(IPEndPoint local)
        {
            _mainSocket.Bind(local);
            _mainSocket.Listen(10);
        }

        public void Start(IPEndPoint local, IPEndPoint remote)
        {
            Bind(local);
            AcceptLoop(remote);
        }

        public void AcceptLoop(IPEndPoint remote)
        {
            CancellationToken token = cts?.Token ?? CancellationToken.None;
            while (!token.IsCancellationRequested)
            {
                var source = _mainSocket.Accept();
                TcpForwarderSlim? destination = null;
                try
                {
                    destination = new TcpForwarderSlim(createCts: false);
                    var state = new State(source, destination._mainSocket);
                    destination.Connect(remote, source);
                    source.BeginReceive(state.Buffer, 0, state.Buffer.Length, 0, OnDataReceive, state);
                }
                catch
                {
                    SafeCloseSocket(source);
                    SafeCloseSocket(destination?._mainSocket);
                }
            }
        }

        private void Connect(EndPoint remoteEndpoint, Socket destination)
        {
            var state = new State(_mainSocket, destination);
            _mainSocket.Connect(remoteEndpoint);
            _mainSocket.BeginReceive(state.Buffer, 0, state.Buffer.Length, SocketFlags.None, OnDataReceive, state);
        }

        private static void OnDataReceive(IAsyncResult result)
        {
            var state = (State)result.AsyncState;
            try
            {
                var bytesRead = state.SourceSocket.EndReceive(result);
                if (bytesRead > 0)
                {
                    state.DestinationSocket.Send(state.Buffer, bytesRead, SocketFlags.None);
                    state.SourceSocket.BeginReceive(state.Buffer, 0, state.Buffer.Length, 0, OnDataReceive, state);
                }
                else
                {
                    state.DestinationSocket.Close();
                    state.SourceSocket.Close();
                }
            }
            catch
            {
                state.DestinationSocket.Close();
                state.SourceSocket.Close();
            }
        }

        public void Stop()
        {
            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    cts.Dispose();
                }
            }

            SafeCloseSocket(_mainSocket);
        }

        private static void SafeCloseSocket(Socket? socket)
        {
            if (socket is null)
            {
                return;
            }

            try
            {
                socket.Close();
            }
            catch
            {
            }
            finally
            {
                socket.Dispose();
            }
        }

        private class State
        {
            public Socket SourceSocket { get; private set; }
            public Socket DestinationSocket { get; private set; }
            public byte[] Buffer { get; private set; }

            public State(Socket source, Socket destination)
            {
                SourceSocket = source;
                DestinationSocket = destination;
                Buffer = new byte[8192];
            }
        }
    }
}
