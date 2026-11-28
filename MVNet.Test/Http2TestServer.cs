using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MVNet.Test
{
    /// <summary>
    /// A minimal HTTP/2 (h2c, prior knowledge) server used by the tests. It answers every HEADERS frame with a
    /// response on the same stream and records how many streams were being served at the same time, which proves
    /// that the client actually multiplexes.
    /// </summary>
    internal sealed class Http2TestServer : IAsyncDisposable
    {
        private static ReadOnlySpan<byte> Preface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private int acceptedConnections;
        private int activeStreams;
        private int maxConcurrentStreams;
        private int completedRequests;
        private int failNextConnection;

        public Http2TestServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

        public int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        public int MaxConcurrentStreams => Volatile.Read(ref maxConcurrentStreams);

        public int CompletedRequests => Volatile.Read(ref completedRequests);

        public TimeSpan Delay { get; set; }

        public int BodySize { get; set; } = 5;

        /// <summary>
        /// When false the server never widens the send window of the client, so a request body is stuck after the
        /// initial 65535 byte window (used to test cancellation of a pending write).
        /// </summary>
        public bool FlowControlUpdates { get; set; } = true;

        /// <summary>
        /// Closes the next connection right after its preface (used to test connection failures).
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

        internal bool ConsumeFailNextConnection() => Interlocked.Exchange(ref failNextConnection, 0) != 0;

        internal void OnStreamStarted()
        {
            int current = Interlocked.Increment(ref activeStreams);

            while (true)
            {
                int observed = Volatile.Read(ref maxConcurrentStreams);
                if (current <= observed)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref maxConcurrentStreams, current, observed) == observed)
                {
                    return;
                }
            }
        }

        internal void OnStreamFinished()
        {
            Interlocked.Decrement(ref activeStreams);
            Interlocked.Increment(ref completedRequests);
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
            Interlocked.Increment(ref acceptedConnections);

            try
            {
                using (client)
                {
                    var connection = new Connection(client.GetStream(), this, cancellationToken);
                    await connection.RunAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException)
            {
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

        private static byte[] EncodeHeaders(params (string Name, string Value)[] headers)
        {
            using var buffer = new MemoryStream();

            foreach (var (name, value) in headers)
            {
                buffer.WriteByte(0x00); // literal header field without indexing, new name
                WriteString(buffer, name);
                WriteString(buffer, value);
            }

            return buffer.ToArray();
        }

        private static void WriteString(Stream stream, string value)
        {
            var bytes = Encoding.ASCII.GetBytes(value);

            // 7 bit length prefix with H = 0 (no Huffman): enough for the short values used by the tests.
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes, 0, bytes.Length);
        }

        private sealed class Connection
        {
            private readonly Stream stream;
            private readonly Http2TestServer server;
            private readonly CancellationToken cancellationToken;
            private readonly SemaphoreSlim sendLock = new(1, 1);

            public Connection(Stream stream, Http2TestServer server, CancellationToken cancellationToken)
            {
                this.stream = stream;
                this.server = server;
                this.cancellationToken = cancellationToken;
            }

            public async Task RunAsync()
            {
                var preface = new byte[Preface.Length];
                if (!await ReadExactlyAsync(preface, 0, preface.Length))
                {
                    return;
                }

                if (!preface.AsSpan().SequenceEqual(Preface))
                {
                    return;
                }

                if (server.ConsumeFailNextConnection())
                {
                    return;
                }

                await SendFrameAsync(4, 0, 0, Array.Empty<byte>()); // server SETTINGS

                var header = new byte[9];

                while (true)
                {
                    if (!await ReadExactlyAsync(header, 0, 9))
                    {
                        return;
                    }

                    int length = (header[0] << 16) | (header[1] << 8) | header[2];
                    byte type = header[3];
                    byte flags = header[4];
                    int streamId = (int)(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5)) & 0x7FFFFFFF);

                    var payload = new byte[length];
                    if (length > 0 && !await ReadExactlyAsync(payload, 0, length))
                    {
                        return;
                    }

                    switch (type)
                    {
                        case 4: // SETTINGS
                            if ((flags & 0x1) == 0)
                            {
                                await SendFrameAsync(4, 0x1, 0, Array.Empty<byte>());
                            }
                            break;

                        case 6: // PING
                            if ((flags & 0x1) == 0)
                            {
                                await SendFrameAsync(6, 0x1, 0, payload);
                            }
                            break;

                        case 1: // HEADERS
                        {
                            bool endHeaders = (flags & 0x4) != 0;

                            while (!endHeaders)
                            {
                                if (!await ReadExactlyAsync(header, 0, 9))
                                {
                                    return;
                                }

                                length = (header[0] << 16) | (header[1] << 8) | header[2];
                                flags = header[4];

                                var continuation = new byte[length];
                                if (length > 0 && !await ReadExactlyAsync(continuation, 0, length))
                                {
                                    return;
                                }

                                endHeaders = (flags & 0x4) != 0;
                            }

                            _ = RespondAsync(streamId);
                            break;
                        }

                        case 0: // DATA
                            if (length > 0 && server.FlowControlUpdates)
                            {
                                // Give the flow control window back, otherwise a client with a request body
                                // would block forever once the initial window is exhausted.
                                await SendFrameAsync(8, 0, 0, Increment(length));
                                await SendFrameAsync(8, 0, streamId, Increment(length));
                            }
                            break;

                        case 7: // GOAWAY
                            return;

                        default:
                            break;
                    }
                }
            }

            private async Task RespondAsync(int streamId)
            {
                server.OnStreamStarted();

                try
                {
                    if (server.Delay > TimeSpan.Zero)
                    {
                        await Task.Delay(server.Delay, cancellationToken);
                    }

                    int size = server.BodySize;
                    var body = new byte[size];
                    Array.Fill(body, (byte)'x');

                    var block = EncodeHeaders((":status", "200"), ("content-type", "text/plain"),
                        ("content-length", size.ToString()));

                    await SendFrameAsync(1, 0x4, streamId, block); // HEADERS + END_HEADERS

                    // A server may not exceed the SETTINGS_MAX_FRAME_SIZE of the client (16384 by default).
                    const int maxDataFrame = 16384;
                    int offset = 0;

                    do
                    {
                        int length = Math.Min(maxDataFrame, body.Length - offset);
                        bool last = offset + length == body.Length;

                        await SendFrameAsync(0, (byte)(last ? 0x1 : 0x0), streamId,
                            body.AsSpan(offset, length).ToArray());

                        offset += length;
                    }
                    while (offset < body.Length);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                    or ObjectDisposedException)
                {
                }
                finally
                {
                    server.OnStreamFinished();
                }
            }

            private static byte[] Increment(int value)
            {
                var payload = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)value);
                return payload;
            }

            private async Task SendFrameAsync(byte type, byte flags, int streamId, byte[] payload)
            {
                var header = new byte[9];
                header[0] = (byte)(payload.Length >> 16);
                header[1] = (byte)(payload.Length >> 8);
                header[2] = (byte)payload.Length;
                header[3] = type;
                header[4] = flags;
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5), (uint)streamId & 0x7FFFFFFF);

                await sendLock.WaitAsync(cancellationToken);

                try
                {
                    await stream.WriteAsync(header, cancellationToken);
                    if (payload.Length > 0)
                    {
                        await stream.WriteAsync(payload, cancellationToken);
                    }

                    await stream.FlushAsync(cancellationToken);
                }
                finally
                {
                    sendLock.Release();
                }
            }

            private async Task<bool> ReadExactlyAsync(byte[] buffer, int offset, int count)
            {
                int read = 0;

                while (read < count)
                {
                    int current = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), cancellationToken);
                    if (current == 0)
                    {
                        return false;
                    }

                    read += current;
                }

                return true;
            }
        }
    }
}
