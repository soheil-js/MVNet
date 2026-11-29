using System.Net;
using System.Net.Sockets;

namespace MVNet.Test
{
    /// <summary>
    /// Accepts TCP connections and then never speaks: no TLS handshake, no response, not a single byte.
    /// <para>
    /// It models the peer that accepted the connection and went silent, which no HTTP test server can express because
    /// the freeze happens before a protocol starts. It is what the TLS handshake and connect timeout tests need.
    /// </para>
    /// </summary>
    internal sealed class StalledServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly List<TcpClient> accepted = [];
        private int acceptedConnections;

        public StalledServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        public int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        private async Task AcceptLoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;

                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                Interlocked.Increment(ref acceptedConnections);

                // The socket stays open and nothing is read or written, so the client's handshake remains pending.
                lock (accepted)
                {
                    accepted.Add(client);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await cts.CancelAsync();
            listener.Stop();

            try
            {
                await acceptLoop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }

            lock (accepted)
            {
                foreach (var client in accepted)
                {
                    client.Dispose();
                }

                accepted.Clear();
            }

            cts.Dispose();
        }
    }
}
