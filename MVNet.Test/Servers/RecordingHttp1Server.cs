using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MVNet.Test
{
    /// <summary>
    /// A request exactly as the server received it from the client. The health suite uses it to prove what the
    /// client really put on the wire (request line, header names and order, framing and body), not only that a
    /// response came back.
    /// </summary>
    internal sealed record CapturedRequest(
        int ConnectionId,
        string Method,
        string Target,
        string Version,
        IReadOnlyList<KeyValuePair<string, string>> Headers,
        byte[] Body)
    {
        /// <summary>The first header with this name (case-insensitive), or null.</summary>
        public string? Header(string name)
            => Headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(h => h.Value)
                .FirstOrDefault();

        public int HeaderCount(string name)
            => Headers.Count(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

        public string BodyText => Encoding.UTF8.GetString(Body);
    }

    /// <summary>
    /// What the server writes back for a request. Everything is raw bytes, so a test can produce any response that
    /// a real (or broken) server could produce.
    /// </summary>
    internal sealed class ServerReply
    {
        private ServerReply(byte[] bytes, bool close)
        {
            Bytes = bytes;
            Close = close;
        }

        public byte[] Bytes { get; }

        /// <summary>Close the connection after the reply was written.</summary>
        public bool Close { get; }

        public static ServerReply Raw(string text, bool close = false)
            => new(Encoding.Latin1.GetBytes(text), close);

        public static ServerReply Raw(byte[] bytes, bool close = false) => new(bytes, close);

        /// <summary>Closes the connection without sending a response.</summary>
        public static ServerReply Abort() => new(Array.Empty<byte>(), true);

        public static ServerReply Ok(string body, params (string Name, string Value)[] headers)
            => Status(200, "OK", body, headers);

        public static ServerReply Status(int code, string reason, string body = "",
            params (string Name, string Value)[] headers)
            => Status(code, reason, Encoding.UTF8.GetBytes(body), headers);

        public static ServerReply Status(int code, string reason, byte[] body,
            params (string Name, string Value)[] headers)
        {
            var head = new StringBuilder();
            head.Append($"HTTP/1.1 {code} {reason}\r\n");

            foreach (var (name, value) in headers)
            {
                head.Append($"{name}: {value}\r\n");
            }

            head.Append($"Content-Length: {body.Length}\r\n\r\n");

            var headBytes = Encoding.Latin1.GetBytes(head.ToString());
            var all = new byte[headBytes.Length + body.Length];
            headBytes.CopyTo(all, 0);
            body.CopyTo(all, headBytes.Length);

            return new ServerReply(all, close: false);
        }

        public static ServerReply Redirect(int code, string location, params (string Name, string Value)[] headers)
            => Status(code, "Redirect", "", [("Location", location), .. headers]);

        /// <summary>A chunked 200 response; every element of <paramref name="chunks"/> is one chunk.</summary>
        public static ServerReply Chunked(params string[] chunks)
        {
            var text = new StringBuilder("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");

            foreach (var chunk in chunks)
            {
                text.Append($"{Encoding.UTF8.GetByteCount(chunk):x}\r\n{chunk}\r\n");
            }

            text.Append("0\r\n\r\n");

            return new ServerReply(Encoding.UTF8.GetBytes(text.ToString()), close: false);
        }
    }

    /// <summary>
    /// A scriptable HTTP/1.1 server that records every request it receives.
    /// <para>
    /// Unlike <see cref="Http1TestServer"/> (which answers with a fixed body and focuses on faults and concurrency
    /// measurement), this server parses the request completely - request line, headers, <c>Content-Length</c> and
    /// chunked bodies - and lets the test decide the reply, so request serialization, redirects, cookies and
    /// response framing can be verified byte for byte.
    /// </para>
    /// </summary>
    internal sealed class RecordingHttp1Server : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly List<CapturedRequest> requests = new();
        private readonly object sync = new();
        private int acceptedConnections;
        private int activeConnections;

        public RecordingHttp1Server(Func<CapturedRequest, ServerReply>? handler = null)
        {
            Handler = handler ?? (request => ServerReply.Ok($"{request.Method} {request.Target}"));

            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        public string Url(string path = "/") => $"http://127.0.0.1:{Port}{path}";

        /// <summary>Decides the reply of every request. Can be replaced while the server runs.</summary>
        public Func<CapturedRequest, ServerReply> Handler { get; set; }

        /// <summary>When set, takes precedence over <see cref="Handler"/> and may delay the reply.</summary>
        public Func<CapturedRequest, Task<ServerReply>>? AsyncHandler { get; set; }

        /// <summary>
        /// Like <see cref="AsyncHandler"/>, but the token is cancelled as soon as the client closes its side of the
        /// connection while the request is being handled. Lets a test observe whether the client really released the
        /// socket (and keeps <see cref="ActiveConnections"/> honest while a slow handler is running).
        /// </summary>
        public Func<CapturedRequest, CancellationToken, Task<ServerReply>>? CancellableHandler { get; set; }

        /// <summary>When greater than zero, replies are written in pieces of this size (simulates TCP segments).</summary>
        public int WriteChunkSize { get; set; }

        public int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        /// <summary>Connections that are still open on the server side.</summary>
        public int ActiveConnections => Volatile.Read(ref activeConnections);

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (sync)
                {
                    return requests.ToArray();
                }
            }
        }

        public CapturedRequest Single()
        {
            var all = Requests;

            if (all.Count != 1)
            {
                throw new Xunit.Sdk.XunitException($"expected exactly one request but the server saw {all.Count}");
            }

            return all[0];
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
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }

                _ = HandleConnectionAsync(client, cts.Token);
            }
        }

        private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
        {
            int connectionId = Interlocked.Increment(ref acceptedConnections);
            Interlocked.Increment(ref activeConnections);

            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var reader = new Reader(stream);

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var request = await ReadRequestAsync(reader, connectionId, cancellationToken);

                        if (request == null)
                        {
                            return;
                        }

                        lock (sync)
                        {
                            requests.Add(request);
                        }

                        ServerReply reply;

                        if (CancellableHandler != null)
                        {
                            using var peerGone = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            var watcher = WatchPeerAsync(client, peerGone);

                            try
                            {
                                reply = await CancellableHandler(request, peerGone.Token);
                            }
                            finally
                            {
                                peerGone.Cancel();
                                await watcher;
                            }
                        }
                        else
                        {
                            reply = AsyncHandler != null ? await AsyncHandler(request) : Handler(request);
                        }

                        if (reply.Bytes.Length > 0)
                        {
                            await stream.WriteSplitAsync(reply.Bytes, WriteChunkSize, TimeSpan.Zero, cancellationToken);
                        }

                        bool clientWantsClose = request.Header("Connection")
                            ?.Contains("close", StringComparison.OrdinalIgnoreCase) == true;

                        if (reply.Close || clientWantsClose)
                        {
                            return;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException)
            {
                // The client went away; nothing to report for a test server.
            }
            finally
            {
                Interlocked.Decrement(ref activeConnections);
            }
        }

        /// <summary>Cancels <paramref name="cts"/> when the peer closed or reset the connection.</summary>
        private static async Task WatchPeerAsync(TcpClient client, CancellationTokenSource cts)
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(30, cts.Token);

                    var socket = client.Client;

                    if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                    {
                        cts.Cancel();
                        return;
                    }
                }
            }
            catch (SocketException)
            {
                cts.Cancel();
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        private static async Task<CapturedRequest?> ReadRequestAsync(Reader reader, int connectionId,
            CancellationToken cancellationToken)
        {
            string? requestLine;

            do
            {
                requestLine = await reader.ReadLineAsync(cancellationToken);

                if (requestLine == null)
                {
                    return null;
                }
            }
            while (requestLine.Length == 0);

            var parts = requestLine.Split(' ', 3);
            var headers = new List<KeyValuePair<string, string>>();
            int contentLength = 0;
            bool chunked = false;

            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken);

                if (line == null)
                {
                    return null;
                }

                if (line.Length == 0)
                {
                    break;
                }

                int colon = line.IndexOf(':');

                if (colon <= 0)
                {
                    continue;
                }

                var name = line[..colon];
                var value = line[(colon + 1)..].Trim();
                headers.Add(new KeyValuePair<string, string>(name, value));

                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(value, out contentLength);
                }
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                         value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    chunked = true;
                }
            }

            byte[] body;

            if (chunked)
            {
                body = await reader.ReadChunkedBodyAsync(cancellationToken) ?? Array.Empty<byte>();
            }
            else
            {
                body = contentLength > 0
                    ? await reader.ReadExactAsync(contentLength, cancellationToken) ?? Array.Empty<byte>()
                    : Array.Empty<byte>();
            }

            return new CapturedRequest(connectionId, parts[0], parts.Length > 1 ? parts[1] : "/",
                parts.Length > 2 ? parts[2] : "", headers, body);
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

        private sealed class Reader
        {
            private readonly Stream stream;
            private readonly byte[] buffer = new byte[16 * 1024];
            private int start;
            private int end;

            public Reader(Stream stream) => this.stream = stream;

            private async ValueTask<int> NextByteAsync(CancellationToken cancellationToken)
            {
                if (start == end)
                {
                    start = 0;
                    end = await stream.ReadAsync(buffer, cancellationToken);

                    if (end == 0)
                    {
                        return -1;
                    }
                }

                return buffer[start++];
            }

            public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
            {
                var line = new StringBuilder();

                while (true)
                {
                    int value = await NextByteAsync(cancellationToken);

                    if (value < 0)
                    {
                        return line.Length == 0 ? null : line.ToString();
                    }

                    if (value == '\n')
                    {
                        if (line.Length > 0 && line[^1] == '\r')
                        {
                            line.Length--;
                        }

                        return line.ToString();
                    }

                    line.Append((char)value);
                }
            }

            public async ValueTask<byte[]?> ReadExactAsync(int count, CancellationToken cancellationToken)
            {
                var data = new byte[count];

                for (int i = 0; i < count; i++)
                {
                    int value = await NextByteAsync(cancellationToken);

                    if (value < 0)
                    {
                        return null;
                    }

                    data[i] = (byte)value;
                }

                return data;
            }

            public async ValueTask<byte[]?> ReadChunkedBodyAsync(CancellationToken cancellationToken)
            {
                var body = new MemoryStream();

                while (true)
                {
                    var sizeLine = await ReadLineAsync(cancellationToken);

                    if (sizeLine == null)
                    {
                        return null;
                    }

                    int semicolon = sizeLine.IndexOf(';');
                    int size = Convert.ToInt32(semicolon >= 0 ? sizeLine[..semicolon] : sizeLine, 16);

                    if (size == 0)
                    {
                        // Trailer section up to the empty line.
                        while (true)
                        {
                            var trailer = await ReadLineAsync(cancellationToken);

                            if (trailer == null || trailer.Length == 0)
                            {
                                return body.ToArray();
                            }
                        }
                    }

                    var chunk = await ReadExactAsync(size, cancellationToken);

                    if (chunk == null)
                    {
                        return null;
                    }

                    body.Write(chunk);
                    await ReadLineAsync(cancellationToken); // the CRLF after the chunk data
                }
            }
        }
    }
}
