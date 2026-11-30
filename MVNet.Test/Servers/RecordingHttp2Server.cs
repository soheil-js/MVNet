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
    /// A request as the HTTP/2 server received it: decoded header block (pseudo headers included, in wire order),
    /// the reassembled body and the stream it arrived on.
    /// </summary>
    internal sealed record H2Request(
        int ConnectionId,
        int StreamId,
        IReadOnlyList<KeyValuePair<string, string>> Headers,
        byte[] Body)
    {
        /// <summary>The first header with exactly this (lower case) name, or null.</summary>
        public string? Header(string name)
            => Headers.Where(h => h.Key == name).Select(h => h.Value).FirstOrDefault();

        public string? Method => Header(":method");

        public string? Path => Header(":path");

        public string? Authority => Header(":authority");

        public string? Scheme => Header(":scheme");

        public string BodyText => Encoding.UTF8.GetString(Body);
    }

    /// <summary>
    /// What the HTTP/2 server answers on a stream.
    /// </summary>
    internal sealed class H2Reply
    {
        public int Status { get; init; } = 200;

        public List<(string Name, string Value)> Headers { get; init; } = new();

        public byte[] Body { get; init; } = Array.Empty<byte>();

        public List<(string Name, string Value)> Trailers { get; init; } = new();

        /// <summary>When set, the stream is reset with this error code instead of being answered.</summary>
        public uint? ResetWith { get; init; }

        public static H2Reply Ok(string body, params (string Name, string Value)[] headers)
            => new() { Body = Encoding.UTF8.GetBytes(body), Headers = [.. headers] };

        public static H2Reply OfSize(int size)
        {
            var body = new byte[size];
            Array.Fill(body, (byte)'x');

            return new H2Reply { Body = body };
        }
    }

    /// <summary>
    /// A real HTTP/2 server (h2c with prior knowledge, or h2 over TLS) that enforces the rules a client has to obey:
    /// it advertises small flow control windows on request and counts every byte a client sends beyond them, it
    /// honors the windows of the client when it writes large responses, it reassembles HEADERS + CONTINUATION blocks
    /// and it records what the client announced in its SETTINGS.
    /// <para>
    /// <see cref="Http2TestServer"/> injects protocol faults; this server verifies that the client speaks the
    /// protocol correctly and that the client's own flow control, framing and stream handling work.
    /// </para>
    /// </summary>
    internal sealed class RecordingHttp2Server : IAsyncDisposable
    {
        private const int DefaultWindow = 65535;
        private const int MaxFramePayload = 16384;

        private static readonly byte[] Preface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray();

        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly object sync = new();
        private readonly List<H2Request> requests = new();
        private readonly List<byte[]> pingAcks = new();
        private readonly Dictionary<ushort, uint> clientSettings = new();
        private int acceptedConnections;
        private int activeConnections;
        private int activeStreams;
        private int maxConcurrentStreams;
        private int settingsAcks;
        private int windowUpdates;
        private long connectionWindowIncrements;
        private int flowControlViolations;
        private int rstStreams;
        private int goAwaysReceived;
        private int serverPingsAnswered;
        private long receivedBodyBytes;

        public RecordingHttp2Server(Func<H2Request, H2Reply>? handler = null)
        {
            Handler = handler ?? (request => H2Reply.Ok($"{request.Method} {request.Path}"));

            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = AcceptLoopAsync();
        }

        public int Port { get; }

        public string Url(string path = "/") => $"{Scheme}://127.0.0.1:{Port}{path}";

        public string Scheme => Certificate is null ? "http" : "https";

        public X509Certificate2? Certificate { get; set; }

        public Func<H2Request, H2Reply> Handler { get; set; }

        /// <summary>When set, takes precedence over <see cref="Handler"/> and may delay the reply.</summary>
        public Func<H2Request, Task<H2Reply>>? AsyncHandler { get; set; }

        /// <summary>SETTINGS_MAX_CONCURRENT_STREAMS announced to the client.</summary>
        public int? AnnouncedMaxConcurrentStreams { get; set; }

        /// <summary>SETTINGS_INITIAL_WINDOW_SIZE announced to the client (the stream level receive window).</summary>
        public int? AnnouncedInitialWindowSize { get; set; }

        /// <summary>Sends a PING right after the SETTINGS and records the acknowledgement.</summary>
        public bool PingOnConnect { get; set; }

        /// <summary>
        /// After this many streams were accepted on a connection, the next HEADERS frame triggers a GOAWAY whose last
        /// stream id is the last accepted stream. That stream and every later one is never processed, exactly like a
        /// server that sheds load with GOAWAY(ENHANCE_YOUR_CALM).
        /// </summary>
        public int? GoAwayAfterAccepting { get; set; }

        /// <summary>The GOAWAY is only sent on the first N connections; later connections are served normally.</summary>
        public int GoAwayConnectionLimit { get; set; } = int.MaxValue;

        /// <summary>Error code of the GOAWAY (0 = NO_ERROR, 11 = ENHANCE_YOUR_CALM).</summary>
        public uint GoAwayErrorCode { get; set; } = 11;

        /// <summary>Close the TCP connection right after the GOAWAY, which is what the server in the field does.</summary>
        public bool CloseAfterGoAway { get; set; }

        public int AcceptedConnections => Volatile.Read(ref acceptedConnections);

        public int ActiveConnections => Volatile.Read(ref activeConnections);

        /// <summary>The highest number of streams that were being served at the same time.</summary>
        public int MaxConcurrentStreams => Volatile.Read(ref maxConcurrentStreams);

        public int SettingsAcksReceived => Volatile.Read(ref settingsAcks);

        /// <summary>WINDOW_UPDATE frames on stream 0 and on streams, together.</summary>
        public int WindowUpdatesReceived => Volatile.Read(ref windowUpdates);

        /// <summary>The sum of all increments the client granted on the connection window.</summary>
        public long ConnectionWindowIncrements => Interlocked.Read(ref connectionWindowIncrements);

        /// <summary>DATA bytes received beyond the window that the server had granted (must stay zero).</summary>
        public int FlowControlViolations => Volatile.Read(ref flowControlViolations);

        public int RstStreamsReceived => Volatile.Read(ref rstStreams);

        public int GoAwaysReceived => Volatile.Read(ref goAwaysReceived);

        public long ReceivedBodyBytes => Interlocked.Read(ref receivedBodyBytes);

        public IReadOnlyList<H2Request> Requests
        {
            get
            {
                lock (sync)
                {
                    return requests.ToArray();
                }
            }
        }

        public IReadOnlyList<byte[]> PingAcks
        {
            get
            {
                lock (sync)
                {
                    return pingAcks.ToArray();
                }
            }
        }

        /// <summary>The SETTINGS the client announced in its first SETTINGS frame (id -> value).</summary>
        public IReadOnlyDictionary<ushort, uint> ClientSettings
        {
            get
            {
                lock (sync)
                {
                    return new Dictionary<ushort, uint>(clientSettings);
                }
            }
        }

        public H2Request Single()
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
            int id = Interlocked.Increment(ref acceptedConnections);
            Interlocked.Increment(ref activeConnections);

            try
            {
                using (client)
                {
                    Stream stream = client.GetStream();

                    if (Certificate != null)
                    {
                        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);

                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = Certificate,
                            ApplicationProtocols = [SslApplicationProtocol.Http2]
                        }, cancellationToken);

                        stream = ssl;
                    }

                    await new Connection(this, id, stream, cancellationToken).RunAsync();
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

        private void OnStreamStarted()
        {
            int current = Interlocked.Increment(ref activeStreams);

            while (true)
            {
                int observed = Volatile.Read(ref maxConcurrentStreams);

                if (current <= observed ||
                    Interlocked.CompareExchange(ref maxConcurrentStreams, current, observed) == observed)
                {
                    return;
                }
            }
        }

        private void OnStreamFinished() => Interlocked.Decrement(ref activeStreams);

        private sealed class StreamState
        {
            public int Id { get; init; }

            public MemoryStream HeaderBlock { get; } = new();

            public List<KeyValuePair<string, string>> Headers { get; set; } = new();

            public MemoryStream Body { get; } = new();

            public bool HeadersComplete { get; set; }

            public bool EndStreamOnHeaders { get; set; }

            public bool Dispatched { get; set; }

            public bool Reset { get; set; }

            public int ReceiveWindow { get; set; }

            public int SendWindow { get; set; }
        }

        private sealed class Listener : hpack.IHeaderListener
        {
            public List<KeyValuePair<string, string>> Fields { get; } = new();

            public void AddHeader(byte[] name, byte[] value, bool sensitive)
                => Fields.Add(new KeyValuePair<string, string>(Encoding.UTF8.GetString(name),
                    Encoding.UTF8.GetString(value)));
        }

        private sealed class Connection
        {
            private readonly RecordingHttp2Server server;
            private readonly int connectionId;
            private readonly Stream stream;
            private readonly CancellationToken cancellationToken;
            private readonly SemaphoreSlim writeLock = new(1, 1);
            private readonly hpack.Decoder decoder = new(1 << 20, 4096);
            private readonly Dictionary<int, StreamState> streams = new();
            private readonly object windowLock = new();
            private TaskCompletionSource windowChanged = NewSignal();
            private int sendConnectionWindow = DefaultWindow;
            private int receiveConnectionWindow = DefaultWindow;
            private int clientInitialStreamWindow = DefaultWindow;
            private int clientMaxFrameSize = MaxFramePayload;
            private int acceptedStreams;
            private int lastAcceptedStreamId;
            private bool goAwaySent;
            private bool settingsRecorded;
            private int continuationStreamId;

            public Connection(RecordingHttp2Server server, int connectionId, Stream stream,
                CancellationToken cancellationToken)
            {
                this.server = server;
                this.connectionId = connectionId;
                this.stream = stream;
                this.cancellationToken = cancellationToken;
            }

            private static TaskCompletionSource NewSignal()
                => new(TaskCreationOptions.RunContinuationsAsynchronously);

            public async Task RunAsync()
            {
                var preface = new byte[Preface.Length];

                if (!await ReadExactAsync(preface, preface.Length) || !preface.AsSpan().SequenceEqual(Preface))
                {
                    return;
                }

                await SendFrameAsync(0x4, 0, 0, BuildSettings());

                if (server.PingOnConnect)
                {
                    await SendFrameAsync(0x6, 0, 0, "MVNetPNG"u8.ToArray());
                }

                var header = new byte[9];

                while (true)
                {
                    if (!await ReadExactAsync(header, 9))
                    {
                        return;
                    }

                    int length = (header[0] << 16) | (header[1] << 8) | header[2];
                    byte type = header[3];
                    byte flags = header[4];
                    int streamId = (int)(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5)) & 0x7FFFFFFF);

                    var payload = new byte[length];

                    if (length > 0 && !await ReadExactAsync(payload, length))
                    {
                        return;
                    }

                    if (!await HandleFrameAsync(type, flags, streamId, payload))
                    {
                        return;
                    }
                }
            }

            private byte[] BuildSettings()
            {
                var settings = new List<(ushort Id, uint Value)>();

                if (server.AnnouncedMaxConcurrentStreams is int max)
                {
                    settings.Add((0x3, (uint)max));
                }

                if (server.AnnouncedInitialWindowSize is int window)
                {
                    settings.Add((0x4, (uint)window));
                }

                var bytes = new byte[settings.Count * 6];

                for (int i = 0; i < settings.Count; i++)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 6), settings[i].Id);
                    BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 6 + 2), settings[i].Value);
                }

                return bytes;
            }

            private int InitialReceiveWindow => server.AnnouncedInitialWindowSize ?? DefaultWindow;

            private async Task<bool> HandleFrameAsync(byte type, byte flags, int streamId, byte[] payload)
            {
                switch (type)
                {
                    case 0x0: // DATA
                        return await HandleDataAsync(flags, streamId, payload);

                    case 0x1: // HEADERS
                        return await HandleHeadersAsync(flags, streamId, payload);

                    case 0x9: // CONTINUATION
                        return await HandleContinuationAsync(flags, streamId, payload);

                    case 0x3: // RST_STREAM
                        Interlocked.Increment(ref server.rstStreams);

                        lock (windowLock)
                        {
                            if (streams.TryGetValue(streamId, out var reset))
                            {
                                reset.Reset = true;
                            }
                        }

                        SignalWindowChanged();
                        return true;

                    case 0x4: // SETTINGS
                        if ((flags & 0x1) != 0)
                        {
                            Interlocked.Increment(ref server.settingsAcks);
                            return true;
                        }

                        ApplyClientSettings(payload);
                        await SendFrameAsync(0x4, 0x1, 0, Array.Empty<byte>());
                        return true;

                    case 0x6: // PING
                        if ((flags & 0x1) != 0)
                        {
                            lock (server.sync)
                            {
                                server.pingAcks.Add(payload);
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref server.serverPingsAnswered);
                            await SendFrameAsync(0x6, 0x1, 0, payload);
                        }

                        return true;

                    case 0x7: // GOAWAY
                        Interlocked.Increment(ref server.goAwaysReceived);
                        return true;

                    case 0x8: // WINDOW_UPDATE
                        int increment = (int)(BinaryPrimitives.ReadUInt32BigEndian(payload) & 0x7FFFFFFF);
                        Interlocked.Increment(ref server.windowUpdates);

                        if (streamId == 0)
                        {
                            Interlocked.Add(ref server.connectionWindowIncrements, increment);
                        }

                        lock (windowLock)
                        {
                            if (streamId == 0)
                            {
                                sendConnectionWindow += increment;
                            }
                            else if (streams.TryGetValue(streamId, out var target))
                            {
                                target.SendWindow += increment;
                            }
                        }

                        SignalWindowChanged();
                        return true;

                    default:
                        return true; // PRIORITY, PUSH_PROMISE and unknown frames are ignored
                }
            }

            private void ApplyClientSettings(byte[] payload)
            {
                lock (server.sync)
                {
                    for (int offset = 0; offset + 6 <= payload.Length; offset += 6)
                    {
                        ushort id = BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(offset));
                        uint value = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(offset + 2));

                        if (!settingsRecorded)
                        {
                            server.clientSettings[id] = value;
                        }

                        if (id == 0x4)
                        {
                            lock (windowLock)
                            {
                                clientInitialStreamWindow = (int)value;
                            }
                        }
                        else if (id == 0x5)
                        {
                            clientMaxFrameSize = (int)value;
                        }
                    }

                    settingsRecorded = true;
                }
            }

            private async Task<bool> HandleHeadersAsync(byte flags, int streamId, byte[] payload)
            {
                int offset = 0;
                int padding = 0;

                if ((flags & 0x8) != 0)
                {
                    padding = payload[offset++];
                }

                if ((flags & 0x20) != 0)
                {
                    offset += 5; // stream dependency + weight
                }

                int fragmentLength = payload.Length - offset - padding;
                StreamState state;

                lock (windowLock)
                {
                    if (!streams.TryGetValue(streamId, out state!))
                    {
                        state = new StreamState
                        {
                            Id = streamId,
                            ReceiveWindow = InitialReceiveWindow,
                            SendWindow = clientInitialStreamWindow
                        };

                        streams[streamId] = state;
                    }
                }

                // A HEADERS frame on a stream that already received its headers carries trailers.
                bool trailers = state.HeadersComplete;

                state.HeaderBlock.SetLength(0);
                state.HeaderBlock.Write(payload, offset, fragmentLength);

                if ((flags & 0x1) != 0)
                {
                    state.EndStreamOnHeaders = true;
                }

                if ((flags & 0x4) == 0)
                {
                    continuationStreamId = streamId;
                    return true;
                }

                return await CompleteHeaderBlockAsync(state, trailers);
            }

            private async Task<bool> HandleContinuationAsync(byte flags, int streamId, byte[] payload)
            {
                StreamState state;

                lock (windowLock)
                {
                    if (continuationStreamId != streamId || !streams.TryGetValue(streamId, out state!))
                    {
                        return false; // a CONTINUATION that does not follow a HEADERS frame is a protocol error
                    }
                }

                state.HeaderBlock.Write(payload, 0, payload.Length);

                if ((flags & 0x4) == 0)
                {
                    return true;
                }

                continuationStreamId = 0;
                return await CompleteHeaderBlockAsync(state, trailers: state.HeadersComplete);
            }

            private async Task<bool> CompleteHeaderBlockAsync(StreamState state, bool trailers)
            {
                var listener = new Listener();
                decoder.Decode(new BinaryReader(new MemoryStream(state.HeaderBlock.ToArray())), listener);
                decoder.EndHeaderBlock();

                if (trailers)
                {
                    if (state.EndStreamOnHeaders)
                    {
                        Dispatch(state);
                    }

                    return true;
                }

                state.Headers = listener.Fields;
                state.HeadersComplete = true;

                // GOAWAY scripting: the HEADERS frame after the accepted ones triggers it and is never processed.
                if (server.GoAwayAfterAccepting is int accepted && connectionId <= server.GoAwayConnectionLimit &&
                    acceptedStreams >= accepted)
                {
                    if (!goAwaySent)
                    {
                        goAwaySent = true;

                        var goAway = new byte[8];
                        BinaryPrimitives.WriteUInt32BigEndian(goAway, (uint)lastAcceptedStreamId);
                        BinaryPrimitives.WriteUInt32BigEndian(goAway.AsSpan(4), server.GoAwayErrorCode);
                        await SendFrameAsync(0x7, 0, 0, goAway);

                        if (server.CloseAfterGoAway)
                        {
                            // Give the accepted streams a moment to be in flight, then drop the connection.
                            await Task.Delay(150, cancellationToken);
                            return false;
                        }
                    }

                    return true; // this stream is above the last stream id: it is not processed
                }

                acceptedStreams++;
                lastAcceptedStreamId = state.Id;

                if (state.EndStreamOnHeaders)
                {
                    Dispatch(state);
                }

                return true;
            }

            private async Task<bool> HandleDataAsync(byte flags, int streamId, byte[] payload)
            {
                int offset = 0;
                int padding = 0;

                if ((flags & 0x8) != 0)
                {
                    padding = payload[offset++];
                }

                int dataLength = payload.Length - offset - padding;
                StreamState? state;

                lock (windowLock)
                {
                    streams.TryGetValue(streamId, out state);

                    receiveConnectionWindow -= payload.Length;

                    if (state != null)
                    {
                        state.ReceiveWindow -= payload.Length;
                    }

                    if (receiveConnectionWindow < 0 || (state != null && state.ReceiveWindow < 0))
                    {
                        Interlocked.Increment(ref server.flowControlViolations);
                    }
                }

                if (state != null)
                {
                    state.Body.Write(payload, offset, dataLength);
                }

                Interlocked.Add(ref server.receivedBodyBytes, dataLength);

                bool ended = (flags & 0x1) != 0;

                if (payload.Length > 0)
                {
                    // Open the windows again as the data is consumed, which is what lets the client continue.
                    lock (windowLock)
                    {
                        receiveConnectionWindow += payload.Length;

                        if (state != null && !ended)
                        {
                            state.ReceiveWindow += payload.Length;
                        }
                    }

                    var update = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(update, (uint)payload.Length);
                    await SendFrameAsync(0x8, 0, 0, update);

                    if (state != null && !ended)
                    {
                        await SendFrameAsync(0x8, 0, streamId, update);
                    }
                }

                if (ended && state != null)
                {
                    Dispatch(state);
                }

                return true;
            }

            private void Dispatch(StreamState state)
            {
                if (state.Dispatched)
                {
                    return;
                }

                state.Dispatched = true;
                server.OnStreamStarted();

                var request = new H2Request(connectionId, state.Id, state.Headers, state.Body.ToArray());

                lock (server.sync)
                {
                    server.requests.Add(request);
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var reply = server.AsyncHandler != null
                            ? await server.AsyncHandler(request)
                            : server.Handler(request);

                        if (state.Reset)
                        {
                            return;
                        }

                        if (reply.ResetWith is uint error)
                        {
                            var payload = new byte[4];
                            BinaryPrimitives.WriteUInt32BigEndian(payload, error);
                            await SendFrameAsync(0x3, 0, state.Id, payload);
                            return;
                        }

                        await WriteResponseAsync(state, reply);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException
                        or OperationCanceledException or TimeoutException)
                    {
                    }
                    finally
                    {
                        server.OnStreamFinished();

                        lock (windowLock)
                        {
                            streams.Remove(state.Id);
                        }
                    }
                });
            }

            private async Task WriteResponseAsync(StreamState state, H2Reply reply)
            {
                var fields = new List<(string Name, string Value)> { (":status", reply.Status.ToString()) };

                foreach (var (name, value) in reply.Headers)
                {
                    fields.Add((name.ToLowerInvariant(), value));
                }

                bool hasBody = reply.Body.Length > 0;
                bool hasTrailers = reply.Trailers.Count > 0;

                await SendHeaderBlockAsync(state.Id, EncodeBlock(fields), endStream: !hasBody && !hasTrailers);

                int offset = 0;

                while (offset < reply.Body.Length)
                {
                    int wanted = Math.Min(Math.Min(clientMaxFrameSize, MaxFramePayload), reply.Body.Length - offset);
                    int granted = await ReserveSendWindowAsync(state, wanted);
                    bool last = offset + granted == reply.Body.Length && !hasTrailers;

                    await SendFrameAsync(0x0, last ? (byte)0x1 : (byte)0, state.Id,
                        reply.Body.AsMemory(offset, granted).ToArray());

                    offset += granted;
                }

                if (hasTrailers)
                {
                    await SendHeaderBlockAsync(state.Id,
                        EncodeBlock(reply.Trailers.Select(t => (t.Name.ToLowerInvariant(), t.Value)).ToList()),
                        endStream: true);
                }
            }

            /// <summary>
            /// Takes up to <paramref name="wanted"/> bytes from the send windows. The server never sends more than
            /// the client allowed, so a large response only completes when the client keeps opening its windows.
            /// </summary>
            private async Task<int> ReserveSendWindowAsync(StreamState state, int wanted)
            {
                while (true)
                {
                    Task wait;

                    lock (windowLock)
                    {
                        int available = Math.Min(sendConnectionWindow, state.SendWindow);

                        if (available > 0)
                        {
                            int take = Math.Min(available, wanted);
                            sendConnectionWindow -= take;
                            state.SendWindow -= take;

                            return take;
                        }

                        wait = windowChanged.Task;
                    }

                    await wait.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                }
            }

            private void SignalWindowChanged()
            {
                TaskCompletionSource previous;

                lock (windowLock)
                {
                    previous = windowChanged;
                    windowChanged = NewSignal();
                }

                previous.TrySetResult();
            }

            private async Task SendHeaderBlockAsync(int streamId, byte[] block, bool endStream)
            {
                var frames = new List<(byte Type, byte Flags, byte[] Payload)>();
                int offset = 0;
                bool first = true;

                do
                {
                    int take = Math.Min(MaxFramePayload, block.Length - offset);
                    bool lastPiece = offset + take >= block.Length;
                    byte flags = 0;

                    if (lastPiece)
                    {
                        flags |= 0x4; // END_HEADERS
                    }

                    if (first && endStream)
                    {
                        flags |= 0x1; // END_STREAM
                    }

                    frames.Add((first ? (byte)0x1 : (byte)0x9, flags, block.AsSpan(offset, take).ToArray()));

                    offset += take;
                    first = false;
                }
                while (offset < block.Length);

                // A header block must not be interleaved with frames of other streams, so it is written atomically.
                await writeLock.WaitAsync(cancellationToken);

                try
                {
                    foreach (var (type, flags, payload) in frames)
                    {
                        await WriteFrameCoreAsync(type, flags, streamId, payload);
                    }

                    await stream.FlushAsync(cancellationToken);
                }
                finally
                {
                    writeLock.Release();
                }
            }

            private static byte[] EncodeBlock(IReadOnlyList<(string Name, string Value)> fields)
            {
                using var buffer = new MemoryStream();

                foreach (var (name, value) in fields)
                {
                    buffer.WriteByte(0x00); // literal header field without indexing, new name, no Huffman
                    WriteString(buffer, name);
                    WriteString(buffer, value);
                }

                return buffer.ToArray();
            }

            private static void WriteString(Stream target, string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);

                // 7 bit prefix integer, H = 0.
                int value = bytes.Length;

                if (value < 127)
                {
                    target.WriteByte((byte)value);
                }
                else
                {
                    target.WriteByte(127);
                    value -= 127;

                    while (value >= 128)
                    {
                        target.WriteByte((byte)((value & 127) | 128));
                        value >>= 7;
                    }

                    target.WriteByte((byte)value);
                }

                target.Write(bytes, 0, bytes.Length);
            }

            private async Task SendFrameAsync(byte type, byte flags, int streamId, byte[] payload)
            {
                await writeLock.WaitAsync(cancellationToken);

                try
                {
                    await WriteFrameCoreAsync(type, flags, streamId, payload);
                    await stream.FlushAsync(cancellationToken);
                }
                finally
                {
                    writeLock.Release();
                }
            }

            private async Task WriteFrameCoreAsync(byte type, byte flags, int streamId, byte[] payload)
            {
                var frame = new byte[9 + payload.Length];
                frame[0] = (byte)(payload.Length >> 16);
                frame[1] = (byte)(payload.Length >> 8);
                frame[2] = (byte)payload.Length;
                frame[3] = type;
                frame[4] = flags;
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(5), (uint)streamId & 0x7FFFFFFF);
                payload.CopyTo(frame, 9);

                await stream.WriteAsync(frame, cancellationToken);
            }

            private async Task<bool> ReadExactAsync(byte[] buffer, int count)
            {
                int read = 0;

                while (read < count)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(read, count - read), cancellationToken);

                    if (n == 0)
                    {
                        return false;
                    }

                    read += n;
                }

                return true;
            }
        }
    }
}
