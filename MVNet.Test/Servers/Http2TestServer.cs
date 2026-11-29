using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MVNet.Test
{
    /// <summary>
    /// The faults that <see cref="Http2TestServer"/> can inject on the first HEADERS frame it receives.
    /// Each one produces a frame the client must reject as a connection error, except
    /// <see cref="UnknownFrameType"/>, which RFC 9113 requires clients to ignore.
    /// </summary>
    public enum Http2ServerFault
    {
        None,

        /// <summary>A DATA frame on a stream that never received its response headers.</summary>
        DataBeforeHeaders,

        /// <summary>A CONTINUATION frame without a preceding HEADERS frame.</summary>
        ContinuationWithoutHeaders,

        /// <summary>A PING frame whose payload is not 8 bytes long.</summary>
        PingWithBadLength,

        /// <summary>A frame larger than the SETTINGS_MAX_FRAME_SIZE advertised by the client.</summary>
        OversizedDataFrame,

        /// <summary>An unknown frame type, which the client has to ignore.</summary>
        UnknownFrameType,

        /// <summary>A DATA frame for stream 1, which the client completed long before the fault fires.</summary>
        DataOnClosedStream,

        /// <summary>A DATA frame for a stream id the client never opened (the "idle" state of RFC 9113, 5.1).</summary>
        DataOnIdleStream,

        /// <summary>A stream level WINDOW_UPDATE error (an increment of 0) on the stream that is being served.</summary>
        StreamWindowUpdateZero
    }

    /// <summary>
    /// A minimal HTTP/2 (h2c prior knowledge, or h2 over TLS when <see cref="Certificate"/> is set) server used by the
    /// tests. It answers every HEADERS frame with a response on the same stream and records how many streams were
    /// being served at the same time, which proves that the client actually multiplexes.
    /// </summary>
    internal sealed class Http2TestServer : IAsyncDisposable
    {
        private const uint RefusedStream = 7;

        private static ReadOnlySpan<byte> Preface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private int acceptedConnections;
        private int activeConnections;
        private int activeStreams;
        private int maxConcurrentStreams;
        private int completedRequests;
        private int failNextConnection;
        private int resetNextStream;
        private int fault;
        private long receivedBodyBytes;

        public Http2TestServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        public string Url(string path) => $"{Scheme}://127.0.0.1:{Port}{path}";

        public int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        /// <summary>
        /// The connections that are still open, which proves that the client disposed a connection (and released the
        /// socket and its read lease) instead of only stopping to use it.
        /// </summary>
        public int ActiveConnections => Volatile.Read(ref activeConnections);

        public int MaxConcurrentStreams => Volatile.Read(ref maxConcurrentStreams);

        public int CompletedRequests => Volatile.Read(ref completedRequests);

        /// <summary>
        /// The request body bytes the server received, which lets a test wait until an upload really reached the
        /// server instead of sleeping for a guessed amount of time.
        /// </summary>
        public long ReceivedBodyBytes => Interlocked.Read(ref receivedBodyBytes);

        /// <summary>
        /// The SETTINGS_MAX_CONCURRENT_STREAMS value announced by the server, or null for the protocol default.
        /// </summary>
        public int? AnnouncedMaxConcurrentStreams { get; set; }

        /// <summary>
        /// When set, the server resets a stream as soon as it received this many bytes of request body on it (once per
        /// stream) instead of widening the flow control window. This is the peer that gives up on a request while the
        /// client is still uploading.
        /// </summary>
        public long? ResetAfterReceiveBytes { get; set; }

        /// <summary>
        /// When set, the server answers a request only after it received END_STREAM, so a request body that the client
        /// cannot finish produces no response at all.
        /// </summary>
        public bool RespondAfterEndStream { get; set; }

        public TimeSpan Delay { get; set; }

        public int BodySize { get; set; } = 5;

        /// <summary>
        /// When set, every accepted connection is wrapped in TLS with this certificate and HTTP/2 is negotiated
        /// through ALPN, which is how the protocol is used in the real world.
        /// </summary>
        public X509Certificate2? Certificate { get; set; }

        /// <summary>
        /// The ALPN protocol advertised by the TLS server. HTTP/2 servers must only advertise "h2".
        /// </summary>
        public string AlpnProtocol { get; set; } = "h2";

        public string Scheme => Certificate is null ? "http" : "https";

        /// <summary>
        /// After this many responses have been written on a connection, the server sends GOAWAY and then stops
        /// answering new streams but keeps the connection open. This is the "graceful shutdown while requests are
        /// active" pattern used by every large HTTP/2 frontend.
        /// </summary>
        public int? GoAwayAfterResponses { get; set; }

        /// <summary>
        /// The last stream id reported in the GOAWAY frame. Streams with a higher id are failed by the client.
        /// </summary>
        public int GoAwayLastStreamId { get; set; }

        /// <summary>
        /// After this many HEADERS frames have been received on a connection the server sends GOAWAY before it
        /// answers any of them. Together with <see cref="GoAwayLastStreamId"/> this makes the graceful drain cases
        /// deterministic: the streams are already open when the client learns about the GOAWAY.
        /// </summary>
        public int? GoAwayAfterHeaders { get; set; }

        /// <summary>
        /// The error code of the GOAWAY frame. Zero is NO_ERROR.
        /// </summary>
        public uint GoAwayErrorCode { get; set; }

        /// <summary>
        /// Resets the payload of the next RST_STREAM. Defaults to CANCEL (8).
        /// </summary>
        public uint ResetStreamErrorCode { get; set; } = 8;

        /// <summary>
        /// Makes the next stream fail with RST_STREAM instead of receiving a response (one shot).
        /// </summary>
        public bool ResetNextStream
        {
            set
            {
                if (value)
                {
                    Interlocked.Exchange(ref resetNextStream, 1);
                }
            }
        }

        /// <summary>
        /// Injects the given fault on the next HEADERS frame (one shot per process: it is consumed by the first
        /// connection that uses it).
        /// </summary>
        public Http2ServerFault Fault
        {
            get => (Http2ServerFault)Volatile.Read(ref fault);
            set => Interlocked.Exchange(ref fault, (int)value);
        }

        /// <summary>
        /// When set, the server reads every HEADERS frame and then never answers: the response stalls before its first
        /// frame, which is what a server that accepted a request and went silent looks like on the wire.
        /// </summary>
        public bool StallResponses { get; set; }

        /// <summary>
        /// When greater than zero, every frame is written in pieces of this many bytes with a flush in between.
        /// </summary>
        public int WriteChunkSize { get; set; }

        public TimeSpan WriteChunkDelay { get; set; }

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

        internal bool ConsumeResetStream() => Interlocked.Exchange(ref resetNextStream, 0) != 0;

        internal Http2ServerFault ConsumeFault() => (Http2ServerFault)Interlocked.Exchange(ref fault, 0);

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
            Interlocked.Increment(ref activeConnections);

            try
            {
                using (client)
                {
                    var stream = await UpgradeAsync(client.GetStream(), cancellationToken).ConfigureAwait(false);
                    var connection = new Connection(stream, this, cancellationToken);
                    await connection.RunAsync();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException or AuthenticationException)
            {
            }
            finally
            {
                Interlocked.Decrement(ref activeConnections);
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
                ApplicationProtocols = [new SslApplicationProtocol(AlpnProtocol)]
            }, cancellationToken).ConfigureAwait(false);

            return ssl;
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
            private int headersReceived;
            private int responsesSent;
            private int highestStreamId;
            private int goAwayLastStreamId;
            private bool goAwaySent;
            private bool goAwayPending;
            private readonly HashSet<int> pendingResponses = new();
            private readonly HashSet<int> resetStreams = new();
            private readonly Dictionary<int, long> receivedBytes = new();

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

                await SendFrameAsync(4, 0, 0, BuildSettings()); // server SETTINGS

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
                            if (streamId > highestStreamId)
                            {
                                highestStreamId = streamId;
                            }

                            bool endHeaders = (flags & 0x4) != 0;
                            bool endStream = (flags & 0x1) != 0;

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

                            if (server.GoAwayAfterHeaders is int goAwayLimit && !goAwaySent &&
                                ++headersReceived >= goAwayLimit)
                            {
                                goAwayLastStreamId = server.GoAwayLastStreamId;
                                goAwaySent = true;

                                await SendGoAwayAsync();
                            }

                            var fault = server.ConsumeFault();

                            if (fault != Http2ServerFault.None)
                            {
                                await ApplyFaultAsync(fault, streamId);

                                if (fault is Http2ServerFault.UnknownFrameType or Http2ServerFault.DataOnClosedStream)
                                {
                                    // The client has to ignore the injected frame, so the stream still gets its
                                    // response and the test can prove that the connection survived.
                                    _ = RespondAsync(streamId);
                                }

                                break;
                            }

                            if (server.RespondAfterEndStream && !endStream)
                            {
                                // Answer once the request body is complete, so a body the client cannot send
                                // produces no response at all.
                                pendingResponses.Add(streamId);
                                break;
                            }

                            _ = RespondAsync(streamId);
                            break;
                        }

                        case 0: // DATA
                        {
                            if (length == 0)
                            {
                                break;
                            }

                            Interlocked.Add(ref server.receivedBodyBytes, length);

                            receivedBytes.TryGetValue(streamId, out long previous);
                            long total = previous + length;
                            receivedBytes[streamId] = total;

                            if (server.ResetAfterReceiveBytes is long limit && total >= limit && resetStreams.Add(streamId))
                            {
                                // The client is stalled on flow control at this point (it cannot have more than the
                                // window outstanding) and the server gives up on the request.
                                await SendFrameAsync(3, 0, streamId, UInt32(server.ResetStreamErrorCode));
                                pendingResponses.Remove(streamId);
                                break;
                            }

                            if (server.FlowControlUpdates)
                            {
                                // Give the flow control window back, otherwise a client with a request body
                                // would block forever once the initial window is exhausted.
                                await SendFrameAsync(8, 0, 0, Increment(length));
                                await SendFrameAsync(8, 0, streamId, Increment(length));
                            }

                            if ((flags & 0x1) != 0 && pendingResponses.Remove(streamId))
                            {
                                _ = RespondAsync(streamId);
                            }

                            break;
                        }

                        case 7: // GOAWAY
                            return;

                        default:
                            break;
                    }
                }
            }

            private byte[] BuildSettings()
            {
                if (server.AnnouncedMaxConcurrentStreams is not int maxConcurrentStreams)
                {
                    return Array.Empty<byte>();
                }

                var payload = new byte[6];
                BinaryPrimitives.WriteUInt16BigEndian(payload, 3); // SETTINGS_MAX_CONCURRENT_STREAMS
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(2), (uint)maxConcurrentStreams);

                return payload;
            }

            private async Task ApplyFaultAsync(Http2ServerFault fault, int streamId)
            {
                switch (fault)
                {
                    case Http2ServerFault.DataBeforeHeaders:
                        // DATA on a stream that never received response headers is a connection error.
                        await SendFrameAsync(0, 0, streamId, new byte[4]);
                        break;

                    case Http2ServerFault.ContinuationWithoutHeaders:
                        await SendFrameAsync(9, 0x4, streamId, Array.Empty<byte>());
                        break;

                    case Http2ServerFault.PingWithBadLength:
                        await SendFrameAsync(6, 0, 0, new byte[4]);
                        break;

                    case Http2ServerFault.OversizedDataFrame:
                        // Larger than the 16384 byte SETTINGS_MAX_FRAME_SIZE advertised by the client.
                        await SendFrameAsync(0, 0, streamId, new byte[20000]);
                        break;

                    case Http2ServerFault.UnknownFrameType:
                        await SendFrameAsync(0xEE, 0, 0, new byte[3]);
                        break;

                    case Http2ServerFault.DataOnClosedStream:
                        // Stream 1 is the first stream the client ever opened, so it was closed long ago.
                        await SendFrameAsync(0, 0, 1, new byte[4]);
                        break;

                    case Http2ServerFault.DataOnIdleStream:
                        // Above every stream the client opened: DATA on an idle stream is a connection error.
                        await SendFrameAsync(0, 0, highestStreamId + 2, new byte[4]);
                        break;

                    case Http2ServerFault.StreamWindowUpdateZero:
                        // A zero increment on a stream is a stream error: the request has to fail while every other
                        // stream and the connection survive.
                        await SendFrameAsync(8, 0, streamId, new byte[4]);
                        break;
                }
            }

            private async Task RespondAsync(int streamId)
            {
                server.OnStreamStarted();

                try
                {
                    if (server.StallResponses)
                    {
                        await StreamHelpers.StallAsync(cancellationToken);
                        return;
                    }

                    if (server.Delay > TimeSpan.Zero)
                    {
                        await Task.Delay(server.Delay, cancellationToken);
                    }

                    // After a graceful GOAWAY the streams up to the announced last stream id are still fully
                    // answered while anything above it is refused, which is what real servers do. The client has to
                    // complete the former and treat the latter as retryable.
                    if (goAwaySent && streamId > goAwayLastStreamId)
                    {
                        await SendFrameAsync(3, 0, streamId, UInt32(RefusedStream));
                        return;
                    }

                    if (server.ConsumeResetStream())
                    {
                        await SendFrameAsync(3, 0, streamId, UInt32(server.ResetStreamErrorCode));
                        return;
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

                    if (!goAwaySent && server.GoAwayAfterResponses is int limit &&
                        Interlocked.Increment(ref responsesSent) >= limit)
                    {
                        goAwayPending = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                    or ObjectDisposedException)
                {
                }
                finally
                {
                    server.OnStreamFinished();

                    if (goAwayPending && !goAwaySent)
                    {
                        // The announced id has to be visible before the flag, otherwise a stream that is finishing
                        // concurrently would be judged against the default of 0.
                        goAwayLastStreamId = server.GoAwayLastStreamId;
                        goAwaySent = true;

                        try
                        {
                            await SendGoAwayAsync();
                        }
                        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException
                            or ObjectDisposedException)
                        {
                        }
                    }
                }
            }

            private Task SendGoAwayAsync()
            {
                int lastStreamId = goAwayLastStreamId;
                var payload = new byte[8];

                BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)lastStreamId & 0x7FFFFFFF);
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4), server.GoAwayErrorCode);

                return SendFrameAsync(7, 0, 0, payload);
            }

            private static byte[] Increment(int value)
            {
                var payload = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)value);
                return payload;
            }

            private static byte[] UInt32(uint value)
            {
                var payload = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(payload, value);
                return payload;
            }

            private async Task SendFrameAsync(byte type, byte flags, int streamId, byte[] payload)
            {
                var frame = new byte[9 + payload.Length];

                frame[0] = (byte)(payload.Length >> 16);
                frame[1] = (byte)(payload.Length >> 8);
                frame[2] = (byte)payload.Length;
                frame[3] = type;
                frame[4] = flags;
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(5), (uint)streamId & 0x7FFFFFFF);
                payload.CopyTo(frame, 9);

                await sendLock.WaitAsync(cancellationToken);

                try
                {
                    await stream.WriteSplitAsync(frame, server.WriteChunkSize, server.WriteChunkDelay,
                        cancellationToken);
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
