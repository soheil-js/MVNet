using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MVNet.Test
{
    internal enum ProxyProtocol
    {
        /// <summary>An HTTP proxy that receives CONNECT and tunnels the bytes.</summary>
        HttpConnect,

        /// <summary>A SOCKS5 proxy without authentication.</summary>
        Socks5
    }

    /// <summary>
    /// A real proxy server for the proxy tests: it performs the handshake, records what the client sent, optionally
    /// splits its replies into several TCP segments, and then tunnels the traffic to the requested destination.
    /// <para>
    /// Tunnelling instead of answering the HTTP request itself is what makes the test end to end: the same request
    /// bytes have to survive the proxy handshake and reach a real HTTP/1.1 server.
    /// </para>
    /// </summary>
    internal sealed class ProxyTestServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly List<string> handshake = [];
        private int acceptedConnections;

        public ProxyTestServer(ProxyProtocol protocol)
        {
            Protocol = protocol;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptLoopAsync();
        }

        public ProxyProtocol Protocol { get; }

        public int Port { get; }

        /// <summary>
        /// The proxy address in the form <see cref="ProxyClient.Parse(string)"/> understands.
        /// </summary>
        public string Url => Protocol == ProxyProtocol.HttpConnect
            ? $"http://127.0.0.1:{Port}"
            : $"socks5://127.0.0.1:{Port}";

        public int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        /// <summary>
        /// When greater than zero, every handshake reply is written in pieces of this many bytes with a delay in
        /// between, so the client sees several TCP segments instead of one.
        /// </summary>
        public int SplitWriteSize { get; set; }

        public TimeSpan SplitWriteDelay { get; set; } = TimeSpan.FromMilliseconds(20);

        /// <summary>
        /// Reads the handshake and then never replies.
        /// </summary>
        public bool StallHandshake { get; set; }

        /// <summary>
        /// Answers CONNECT with 407 (HTTP) or with reply code 5 (SOCKS5) instead of opening the tunnel.
        /// </summary>
        public bool RejectConnect { get; set; }

        /// <summary>
        /// The handshake lines received so far, used to assert on what the client actually sent.
        /// </summary>
        public string[] HandshakeSnapshot
        {
            get
            {
                lock (handshake)
                {
                    return [.. handshake];
                }
            }
        }

        private void Record(string line)
        {
            lock (handshake)
            {
                handshake.Add(line);
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;

                try
                {
                    client = await listener.AcceptTcpClientAsync(cts.Token);
                }
                // A SocketException here means the listener is going away (or a queued connection was reset while
                // it was being accepted). Retrying would spin the loop, so the proxy simply stops.
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                _ = HandleAsync(client, cts.Token);
            }
        }

        private async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref acceptedConnections);

            try
            {
                using (client)
                {
                    var stream = client.GetStream();

                    if (Protocol == ProxyProtocol.HttpConnect)
                    {
                        await HandleHttpConnectAsync(stream, cancellationToken);
                    }
                    else
                    {
                        await HandleSocks5Async(stream, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException)
            {
            }
        }

        private async Task HandleHttpConnectAsync(Stream stream, CancellationToken cancellationToken)
        {
            var request = await ReadUntilAsync(stream, "\r\n\r\n", cancellationToken);

            if (request is null)
            {
                return;
            }

            Record(request);

            if (StallHandshake)
            {
                await StreamHelpers.StallAsync(cancellationToken);
                return;
            }

            if (RejectConnect)
            {
                await stream.WriteSplitAsync(
                    Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\n" +
                                            "Proxy-Authenticate: Basic realm=\"mvnet-test\"\r\n" +
                                            "Content-Length: 0\r\n\r\n"),
                    SplitWriteSize, SplitWriteDelay, cancellationToken);
                return;
            }

            var firstLine = request.Split("\r\n")[0].Split(' ');
            var target = firstLine[1];

            int separator = target.LastIndexOf(':');
            var host = target[..separator];
            var port = int.Parse(target[(separator + 1)..]);

            await stream.WriteSplitAsync(
                Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"),
                SplitWriteSize, SplitWriteDelay, cancellationToken);

            await TunnelAsync(stream, host, port, cancellationToken);
        }

        private async Task HandleSocks5Async(Stream stream, CancellationToken cancellationToken)
        {
            var greeting = await ReadExactlyAsync(stream, 2, cancellationToken);

            if (greeting is null)
            {
                return;
            }

            var methods = await ReadExactlyAsync(stream, greeting[1], cancellationToken);

            if (methods is null)
            {
                return;
            }

            Record($"greeting v{greeting[0]} methods={greeting[1]}");

            if (StallHandshake)
            {
                await StreamHelpers.StallAsync(cancellationToken);
                return;
            }

            await stream.WriteSplitAsync(new byte[] { 5, 0 }, SplitWriteSize, SplitWriteDelay, cancellationToken);

            var request = await ReadExactlyAsync(stream, 4, cancellationToken);

            if (request is null)
            {
                return;
            }

            string host;

            switch (request[3])
            {
                case 1: // IPv4
                {
                    var address = await ReadExactlyAsync(stream, 4, cancellationToken);

                    if (address is null)
                    {
                        return;
                    }

                    host = new IPAddress(address).ToString();
                    break;
                }

                case 3: // domain name
                {
                    var length = await ReadExactlyAsync(stream, 1, cancellationToken);

                    if (length is null)
                    {
                        return;
                    }

                    var name = await ReadExactlyAsync(stream, length[0], cancellationToken);

                    if (name is null)
                    {
                        return;
                    }

                    host = Encoding.ASCII.GetString(name);
                    break;
                }

                case 4: // IPv6
                {
                    var address = await ReadExactlyAsync(stream, 16, cancellationToken);

                    if (address is null)
                    {
                        return;
                    }

                    host = new IPAddress(address).ToString();
                    break;
                }

                default:
                    return;
            }

            var portBytes = await ReadExactlyAsync(stream, 2, cancellationToken);

            if (portBytes is null)
            {
                return;
            }

            int port = (portBytes[0] << 8) | portBytes[1];
            Record($"connect {host}:{port}");

            if (RejectConnect)
            {
                // 0x05 = connection refused
                await stream.WriteSplitAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }, SplitWriteSize,
                    SplitWriteDelay, cancellationToken);
                return;
            }

            // 0x00 = succeeded, bound address 0.0.0.0:0
            await stream.WriteSplitAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, SplitWriteSize,
                SplitWriteDelay, cancellationToken);

            await TunnelAsync(stream, host, port, cancellationToken);
        }

        private static async Task TunnelAsync(Stream client, string host, int port, CancellationToken cancellationToken)
        {
            using var upstream = new TcpClient();

            await upstream.ConnectAsync(host, port, cancellationToken);

            var target = upstream.GetStream();

            var clientToTarget = client.CopyToAsync(target, cancellationToken);
            var targetToClient = target.CopyToAsync(client, cancellationToken);

            await Task.WhenAny(clientToTarget, targetToClient);

            // Closing the upstream side aborts the copy that is still pending, so both tasks are observed.
            upstream.Dispose();

            try
            {
                await Task.WhenAll(clientToTarget, targetToClient);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException)
            {
            }
        }

        private static async Task<string?> ReadUntilAsync(Stream stream, string terminator,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];
            var text = new StringBuilder();
            int matched = 0;

            while (text.Length < 64 * 1024)
            {
                int read = await stream.ReadAsync(buffer, cancellationToken);

                if (read == 0)
                {
                    return null;
                }

                for (int i = 0; i < read; i++)
                {
                    char current = (char)buffer[i];
                    text.Append(current);

                    if (current == terminator[matched])
                    {
                        matched++;

                        if (matched == terminator.Length)
                        {
                            return text.ToString();
                        }
                    }
                    else
                    {
                        matched = current == terminator[0] ? 1 : 0;
                    }
                }
            }

            return text.ToString();
        }

        private static async Task<byte[]?> ReadExactlyAsync(Stream stream, int count,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[count];
            int read = 0;

            while (read < count)
            {
                int current = await stream.ReadAsync(buffer.AsMemory(read, count - read), cancellationToken);

                if (current == 0)
                {
                    return null;
                }

                read += current;
            }

            return buffer;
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

            cts.Dispose();
        }
    }
}
