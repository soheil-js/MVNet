using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MVNet.Test
{
    /// <summary>
    /// A minimal HTTP/1.1 server used by the tests. It records how many exchanges are in flight at the same time,
    /// which is how the concurrency tests prove that concurrent requests really run in parallel on separate
    /// connections instead of being serialized.
    /// <para>
    /// Every fault knob below is opt-in and defaults to the behaviour the concurrency tests rely on: one write per
    /// response, no TLS, a well formed <c>Content-Length</c> response.
    /// </para>
    /// </summary>
    internal sealed class Http1TestServer : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private int acceptedConnections;
        private int activeExchanges;
        private int maxConcurrentExchanges;
        private int completedRequests;
        private int failNextConnection;

        public Http1TestServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        public string Url(string path) => $"{Scheme}://127.0.0.1:{Port}{path}";

        public int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        public int MaxConcurrentExchanges => Volatile.Read(ref maxConcurrentExchanges);

        public int CompletedRequests => Volatile.Read(ref completedRequests);

        public TimeSpan Delay { get; set; }

        public int BodySize { get; set; } = 5;

        public bool KeepAlive { get; set; } = true;

        /// <summary>
        /// When set, every accepted connection is wrapped in TLS with this certificate, and <see cref="Url"/>
        /// returns an <c>https</c> address.
        /// </summary>
        public X509Certificate2? Certificate { get; set; }

        /// <summary>
        /// The ALPN protocols advertised by the TLS server. Null means "do not advertise any".
        /// </summary>
        public List<SslApplicationProtocol>? TlsApplicationProtocols { get; set; }

        public string Scheme => Certificate is null ? "http" : "https";

        /// <summary>
        /// When set, this text is written verbatim instead of the default response. It allows malformed status
        /// lines, informational responses, 204/304 responses, chunked bodies with trailers and anything else that
        /// the fixed response cannot express.
        /// </summary>
        public string? ForcedRawResponse { get; set; }

        /// <summary>
        /// Reads the request and then never answers, keeping the connection open. Models a server that accepts a
        /// request and stalls before sending a single byte of the response.
        /// </summary>
        public bool StallBeforeResponse { get; set; }

        /// <summary>
        /// Writes only the first N bytes of the response and then stalls forever. Models a response that is cut
        /// off in the middle of the status line, of the headers or of the body.
        /// </summary>
        public int? StallAfterResponseBytes { get; set; }

        /// <summary>
        /// When greater than zero, responses are written in pieces of this many bytes with a flush in between.
        /// </summary>
        public int WriteChunkSize { get; set; }

        /// <summary>
        /// The delay between the pieces written when <see cref="WriteChunkSize"/> is set.
        /// </summary>
        public TimeSpan WriteChunkDelay { get; set; }

        /// <summary>
        /// Makes the next accepted connection fail immediately (used to test connection failures).
        /// </summary>
        public bool FailNextConnection
        {
            set
            {
                if (value)
                {
                    Interlocked.Exchange(ref failNextConnection, 1);
                }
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
                // it was being accepted). Retrying would spin the loop, so the server simply stops: every test owns
                // its server and creates a new one for the next scenario.
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                _ = HandleConnectionAsync(client, cts.Token);
            }
        }

        private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref acceptedConnections);

            try
            {
                using (client)
                {
                    if (Interlocked.Exchange(ref failNextConnection, 0) != 0)
                    {
                        return;
                    }

                    var stream = await UpgradeAsync(client.GetStream(), cancellationToken).ConfigureAwait(false);
                    var reader = new RequestReader(stream);

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var requestLine = await reader.ReadLineAsync(cancellationToken);
                        if (requestLine == null)
                        {
                            return;
                        }

                        if (requestLine.Length == 0)
                        {
                            continue;
                        }

                        var parts = requestLine.Split(' ');
                        var method = parts.Length > 0 ? parts[0] : "GET";
                        var path = parts.Length > 1 ? parts[1] : "/";
                        bool isHead = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

                        int contentLength = 0;
                        bool chunked = false;
                        bool close = !KeepAlive;

                        while (true)
                        {
                            var header = await reader.ReadLineAsync(cancellationToken);
                            if (header == null)
                            {
                                return;
                            }

                            if (header.Length == 0)
                            {
                                break;
                            }

                            int separator = header.IndexOf(':');
                            if (separator <= 0)
                            {
                                continue;
                            }

                            var name = header[..separator].Trim();
                            var value = header[(separator + 1)..].Trim();

                            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                            {
                                int.TryParse(value, out contentLength);
                            }
                            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                                     value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                            {
                                chunked = true;
                            }
                            else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                                     value.Contains("close", StringComparison.OrdinalIgnoreCase))
                            {
                                close = true;
                            }
                        }

                        if (path.StartsWith("/stall", StringComparison.Ordinal))
                        {
                            // Deliberately never read the body: the client's write has to block until it is cancelled.
                            await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
                            return;
                        }

                        if (contentLength > 0)
                        {
                            if (!await reader.SkipAsync(contentLength, cancellationToken))
                            {
                                return;
                            }
                        }
                        else if (chunked)
                        {
                            if (!await reader.ReadChunkedAsync(cancellationToken))
                            {
                                return;
                            }
                        }

                        if (path.StartsWith("/close", StringComparison.Ordinal))
                        {
                            return; // abort without a response
                        }

                        int size = BodySize;
                        if (path.StartsWith("/bytes/", StringComparison.Ordinal) &&
                            int.TryParse(path["/bytes/".Length..], out var requestedSize))
                        {
                            size = requestedSize;
                        }

                        var delay = Delay;
                        if (path.StartsWith("/slow/", StringComparison.Ordinal) &&
                            int.TryParse(path["/slow/".Length..], out var delayMs))
                        {
                            delay = TimeSpan.FromMilliseconds(delayMs);
                        }

                        Interlocked.Increment(ref activeExchanges);
                        UpdateMaxConcurrent();

                        try
                        {
                            if (delay > TimeSpan.Zero)
                            {
                                await Task.Delay(delay, cancellationToken);
                            }

                            if (StallBeforeResponse)
                            {
                                await StreamHelpers.StallAsync(cancellationToken);
                                return;
                            }

                            await WriteResponseAsync(stream, BuildResponse(size, close, isHead), cancellationToken);
                            Interlocked.Increment(ref completedRequests);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activeExchanges);
                        }

                        if (close)
                        {
                            return;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException or AuthenticationException)
            {
                // The client went away (cancellation, connection reset, a rejected certificate, ...):
                // nothing to do for a test server.
            }
        }

        private async Task<Stream> UpgradeAsync(NetworkStream networkStream, CancellationToken cancellationToken)
        {
            if (Certificate is null)
            {
                return networkStream;
            }

            var ssl = new SslStream(networkStream, leaveInnerStreamOpen: false);

            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = Certificate,
                ApplicationProtocols = TlsApplicationProtocols
            }, cancellationToken).ConfigureAwait(false);

            return ssl;
        }

        private byte[] BuildResponse(int size, bool close, bool omitBody)
        {
            if (ForcedRawResponse != null)
            {
                return Encoding.ASCII.GetBytes(ForcedRawResponse);
            }

            var body = new byte[size];
            Array.Fill(body, (byte)'x');

            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {size}\r\nConnection: {(close ? "close" : "keep-alive")}\r\n\r\n");

            // A HEAD response announces the length of the representation without sending it.
            if (omitBody)
            {
                return head;
            }

            var response = new byte[head.Length + body.Length];
            head.CopyTo(response, 0);
            body.CopyTo(response, head.Length);

            return response;
        }

        private async Task WriteResponseAsync(Stream stream, byte[] payload, CancellationToken cancellationToken)
        {
            int stallAfter = StallAfterResponseBytes ?? int.MaxValue;

            if (stallAfter >= payload.Length)
            {
                await stream.WriteSplitAsync(payload, WriteChunkSize, WriteChunkDelay, cancellationToken);
                return;
            }

            if (stallAfter > 0)
            {
                await stream.WriteSplitAsync(payload.AsMemory(0, stallAfter), WriteChunkSize, WriteChunkDelay,
                    cancellationToken);
            }

            await StreamHelpers.StallAsync(cancellationToken);
        }

        private void UpdateMaxConcurrent()
        {
            int current = Volatile.Read(ref activeExchanges);

            while (true)
            {
                int observed = Volatile.Read(ref maxConcurrentExchanges);
                if (current <= observed)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref maxConcurrentExchanges, current, observed) == observed)
                {
                    return;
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

            cts.Dispose();
        }

        private static int IndexOfCrlf(byte[] buffer, int start, int end)
        {
            for (int i = start; i + 1 < end; i++)
            {
                if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n')
                {
                    return i;
                }
            }

            return -1;
        }

        private sealed class RequestReader
        {
            private readonly Stream stream;
            private readonly byte[] buffer = new byte[8192];
            private int start;
            private int end;
            private bool endOfStream;

            public RequestReader(Stream stream) => this.stream = stream;

            private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
            {
                if (endOfStream)
                {
                    return false;
                }

                if (end == buffer.Length)
                {
                    if (start > 0)
                    {
                        Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                        end -= start;
                        start = 0;
                    }
                    else
                    {
                        throw new IOException("The test request is too large.");
                    }
                }

                int read = await stream.ReadAsync(buffer.AsMemory(end), cancellationToken);
                if (read == 0)
                {
                    endOfStream = true;
                    return false;
                }

                end += read;
                return true;
            }

            public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
            {
                while (true)
                {
                    int index = IndexOfCrlf(buffer, start, end);
                    if (index >= 0)
                    {
                        var line = Encoding.ASCII.GetString(buffer, start, index - start);
                        start = index + 2;
                        return line;
                    }

                    if (!await FillAsync(cancellationToken))
                    {
                        return null;
                    }
                }
            }

            public async ValueTask<bool> SkipAsync(long count, CancellationToken cancellationToken)
            {
                long remaining = count;

                while (remaining > 0)
                {
                    if (start == end && !await FillAsync(cancellationToken))
                    {
                        return false;
                    }

                    int take = (int)Math.Min(remaining, end - start);
                    start += take;
                    remaining -= take;

                    if (start == end)
                    {
                        start = 0;
                        end = 0;
                    }
                }

                return true;
            }

            public async ValueTask<bool> ReadChunkedAsync(CancellationToken cancellationToken)
            {
                while (true)
                {
                    var line = await ReadLineAsync(cancellationToken);
                    if (line == null)
                    {
                        return false;
                    }

                    var sizeText = line.Split(';')[0].Trim();
                    if (!int.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out int size))
                    {
                        return false;
                    }

                    if (size == 0)
                    {
                        while (true)
                        {
                            var trailer = await ReadLineAsync(cancellationToken);
                            if (trailer == null || trailer.Length == 0)
                            {
                                return true;
                            }
                        }
                    }

                    if (!await SkipAsync(size, cancellationToken))
                    {
                        return false;
                    }

                    if (await ReadLineAsync(cancellationToken) == null)
                    {
                        return false;
                    }
                }
            }
        }
    }
}
