using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using MVNet.Helpers;
using MVNet.Transport;

namespace MVNet.Protocols.Http2
{
    internal sealed class Http2Request
    {
        /// <summary>
        /// All header fields of the request, pseudo-headers first.
        /// </summary>
        public required IReadOnlyList<Http2HeaderField> Headers { get; init; }

        public byte[]? Body { get; init; }

        /// <summary>
        /// If false the response body is not read: the stream is cancelled as soon as the headers arrived.
        /// </summary>
        public bool ReadBody { get; init; } = true;

        /// <summary>
        /// Receives the frames of the request (headers and the first data frames).
        /// </summary>
        public Action<byte[]>? RawSink { get; init; }

        /// <summary>
        /// The inactivity timeout of the stream (see <see cref="FetchClient.ReadWriteTimeOut"/>), or
        /// <see cref="Timeout.InfiniteTimeSpan"/>. It bounds how long the request waits without any progress in either
        /// direction - uploading the request body (including waiting for flow control credit) or waiting for response
        /// frames - not how long the complete exchange may take.
        /// </summary>
        public TimeSpan InactivityTimeout { get; init; } = Timeout.InfiniteTimeSpan;
    }

    internal sealed class Http2Response
    {
        public required int Status { get; init; }

        /// <summary>
        /// The response header fields (pseudo-headers removed), names are lower case.
        /// </summary>
        public required List<KeyValuePair<string, string>> Headers { get; init; }

        /// <summary>
        /// The raw (still compressed) body, or null if it was not read.
        /// </summary>
        public MemoryStream? Body { get; init; }
    }

    /// <summary>
    /// A client side HTTP/2 connection (RFC 9113) that carries any number of concurrent streams.
    /// <para>
    /// Three things are coordinated, and nothing else:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// The connection-level frame reader: one dedicated loop owns the read lease of the transport for the whole
    /// lifetime of the connection and dispatches frames to the stream table.
    /// </description></item>
    /// <item><description>
    /// The connection-level frame writer: frames are appended to a single buffer under a lock (which keeps frame
    /// boundaries and the HPACK encoder order intact) and written under the write lease of the transport.
    /// </description></item>
    /// <item><description>
    /// Connection-level flow control, which is shared by all streams, and the per-stream windows.
    /// </description></item>
    /// </list>
    /// <para>
    /// A request never holds a lock while waiting for its response, so streams make progress independently and the
    /// connection is genuinely multiplexed.
    /// </para>
    /// <para>
    /// The lifetime is the state machine of <see cref="Http2ConnectionState"/>: the connection accepts new streams
    /// until the server sends GOAWAY, then drains the streams it already owns, and finally closes itself (stopping the
    /// reader, releasing the read lease and raising <see cref="Closed"/>). The pool never disposes a connection that
    /// still owns streams; it only stops selecting it.
    /// </para>
    /// </summary>
    internal sealed class Http2Connection : IDisposable
    {
        private const int DefaultWindowSize = 65535;
        private static readonly TimeSpan SettingsTimeout = TimeSpan.FromSeconds(30);

        private static ReadOnlySpan<byte> ConnectionPreface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

        /// <summary>
        /// Where a stream id sits in the stream space of this connection.
        /// </summary>
        private enum StreamState
        {
            /// <summary>A stream that this connection is still serving.</summary>
            Open,

            /// <summary>A stream this connection opened earlier and already completed or reset.</summary>
            Closed,

            /// <summary>A stream id that was never used (or a peer-initiated one, which this client never allows).</summary>
            Idle
        }

        private readonly TransportConnection transport;
        private readonly Http2Options options;
        private readonly HPackCodec hpack;
        private readonly Http2FrameWriter writer = new();
        private readonly object sync = new();
        private readonly Dictionary<int, Http2Stream> streams = new();
        private readonly AsyncSignal settingsSignal = new();
        private readonly AsyncSignal sendWindowSignal = new();
        private readonly AsyncSignal streamSlotSignal = new();
        private readonly CancellationTokenSource lifetime = new();

        // Limits announced by the server. Until its SETTINGS frame arrives the protocol defaults apply.
        private int peerMaxFrameSize = 16384;
        private int peerInitialWindowSize = DefaultWindowSize;
        private int peerMaxConcurrentStreams = int.MaxValue;

        // Flow control of what we send
        private long connectionSendWindow = DefaultWindowSize;

        // Flow control of what we receive: bytes consumed but not yet given back with a WINDOW_UPDATE
        private long connectionReceiveUnacked;

        /// <summary>
        /// Incremented for every byte a successful read returned. Requests use it to detect a connection that stopped
        /// making progress, and because it counts bytes (not frames) a slowly delivered frame still counts as
        /// progress.
        /// </summary>
        private long activity;

        private int nextStreamId = 1;
        private Http2ConnectionState state = Http2ConnectionState.Accepting;
        private bool unresponsive;
        private int goAwayLastStreamId = int.MaxValue;
        private bool settingsReceived;
        private Exception? closeReason;
        private int started;
        private int disposed;

        public Http2Connection(TransportConnection transport, Http2Options options)
        {
            ArgumentNullException.ThrowIfNull(transport);
            ArgumentNullException.ThrowIfNull(options);

            this.transport = transport;
            this.options = options;
            hpack = new HPackCodec(options.HeaderTableSize, options.MaxHeaderListSize);
        }

        /// <summary>
        /// Raised once when the connection is closed, so the owner can drop it from its pool.
        /// </summary>
        public event Action<Http2Connection>? Closed;

        /// <summary>
        /// The lifecycle state of the connection.
        /// </summary>
        internal Http2ConnectionState State
        {
            get
            {
                lock (sync)
                {
                    return state;
                }
            }
        }

        /// <summary>
        /// Whether the connection is closed (or closing).
        /// </summary>
        public bool IsClosed => State == Http2ConnectionState.Closed;

        /// <summary>
        /// Whether a new stream may still be opened on this connection.
        /// <para>
        /// A connection whose request timed out with no progress from the server is not selectable any more, even
        /// though the streams it already carries keep running: the pool opens a fresh connection for the next
        /// request instead of putting it on a connection that is not answering.
        /// </para>
        /// </summary>
        public bool CanOpenStream
        {
            get
            {
                lock (sync)
                {
                    return state == Http2ConnectionState.Accepting && !unresponsive;
                }
            }
        }

        /// <summary>
        /// Sends the connection preface and starts the connection-level frame reader.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            options.Validate();

            if (Interlocked.Exchange(ref started, 1) != 0)
            {
                throw new InvalidOperationException("The HTTP/2 connection was already started.");
            }

            lock (sync)
            {
                AppendConnectionPreface();
            }

            await FlushAsync(cancellationToken).ConfigureAwait(false);

            _ = ReadLoopAsync();
        }

        /// <summary>
        /// Sends <paramref name="request"/> on a new stream and waits for its complete response.
        /// Several calls may run at the same time: each one gets its own stream id and its own state.
        /// </summary>
        public async Task<Http2Response> SendAsync(Http2Request request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);

            await WaitForSettingsAsync(request.InactivityTimeout, cancellationToken).ConfigureAwait(false);

            byte[]? body = request.Body is { Length: > 0 } ? request.Body : null;
            var stream = await RegisterStreamAsync(request, body, cancellationToken).ConfigureAwait(false);

            try
            {
                await SendRequestBodyAsync(stream, body, request.InactivityTimeout, cancellationToken)
                    .ConfigureAwait(false);
                return await AwaitResponseAsync(stream, request.InactivityTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                await ResetStreamAsync(stream).ConfigureAwait(false);
                throw;
            }
        }

        #region Streams

        private async Task<Http2Stream> RegisterStreamAsync(Http2Request request, byte[]? body,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                Http2Stream? stream = null;
                byte[] raw = Array.Empty<byte>();

                lock (sync)
                {
                    ThrowIfClosed();

                    if (state != Http2ConnectionState.Accepting || unresponsive)
                    {
                        // GOAWAY arrived, or a request on this connection timed out because the server stopped
                        // making progress: the connection must not carry a new stream. Nothing was written, so the
                        // request provably did not run and may be sent again elsewhere. No retry policy is applied
                        // here: the caller decides.
                        throw new Http2Exception(Http2ErrorCode.RefusedStream,
                            unresponsive
                                ? "The connection is unresponsive after an inactivity timeout and cannot carry new streams."
                                : "The connection is draining after GOAWAY and cannot carry new streams.",
                            isConnectionError: true, streamId: 0, isRetryable: true);
                    }

                    if (streams.Count < peerMaxConcurrentStreams)
                    {
                        int id = nextStreamId;
                        nextStreamId += 2;

                        stream = new Http2Stream(id, request.ReadBody)
                        {
                            SendWindow = peerInitialWindowSize
                        };

                        streams.Add(id, stream);

                        // The stream id is allocated, the header block is encoded and the frames are appended
                        // under one lock. Stream ids must reach the wire in increasing order (RFC 9113, 5.1.1),
                        // and the HPACK blocks must be written in the order they were encoded.
                        int start = writer.Length;
                        var block = hpack.Encode(request.Headers);
                        AppendHeaderBlock(stream.Id, block, body == null);
                        AppendDataFrames(stream, body);

                        if (request.RawSink != null)
                        {
                            raw = writer.Snapshot(start, writer.Length - start);
                        }
                    }
                }

                if (stream == null)
                {
                    // The server limits the number of concurrent streams: wait for one to finish instead of
                    // piling up streams it would refuse.
                    await streamSlotSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    if (raw.Length > 0)
                    {
                        request.RawSink!(raw);
                    }

                    await FlushAsync(request.InactivityTimeout, cancellationToken).ConfigureAwait(false);
                    return stream;
                }
                catch
                {
                    await ResetStreamAsync(stream).ConfigureAwait(false);
                    throw;
                }
            }
        }

        /// <summary>
        /// Sends the request body of <paramref name="stream"/> and waits for the peer to give back flow control
        /// credit when the windows are exhausted.
        /// <para>
        /// <paramref name="inactivityTimeout"/> also covers the upload: every batch of DATA frames that is turned into
        /// frames is progress and starts a new inactivity period, so an upload that keeps flowing (however slowly)
        /// completes, while a peer that never widens the window or never accepts the bytes fails the request with
        /// <see cref="TimeoutException"/>. A stream that is dropped meanwhile ends the upload through the stream
        /// signals instead of waiting for the timeout.
        /// </para>
        /// </summary>
        private async Task SendRequestBodyAsync(Http2Stream stream, byte[]? body, TimeSpan inactivityTimeout,
            CancellationToken cancellationToken)
        {
            if (body == null)
            {
                return;
            }

            long lastProgress = Stopwatch.GetTimestamp();

            while (true)
            {
                bool appended;
                bool finished;

                lock (sync)
                {
                    if (stream.Completed)
                    {
                        // Completed or dropped while the body was being sent: it can never accept more DATA. The
                        // outcome of the stream (response, reset, connection failure) is reported by the response
                        // wait, so this upload is simply over.
                        return;
                    }

                    ThrowIfClosed();

                    int before = stream.DataOffset;
                    AppendDataFrames(stream, body);
                    appended = stream.DataOffset != before;
                    finished = stream.RequestEnded;
                }

                if (appended)
                {
                    lastProgress = Stopwatch.GetTimestamp();

                    // The write is bounded by the same inactivity timeout: a peer that stops reading the connection
                    // must not block the upload forever either.
                    await FlushAsync(inactivityTimeout, cancellationToken).ConfigureAwait(false);
                }

                if (finished)
                {
                    return;
                }

                // The flow control windows are exhausted: wait until the peer gives some room back.
                if (!AsyncTimeouts.IsEnabled(inactivityTimeout))
                {
                    await WaitForSendWindowAsync(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                TimeSpan remaining = inactivityTimeout - Stopwatch.GetElapsedTime(lastProgress);

                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException(
                        $"The upload on the HTTP/2 stream made no progress within {inactivityTimeout}.");
                }

                await WaitForSendWindowAsync(remaining, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Waits for the next flow control credit, for <paramref name="wait"/> to elapse, or for the stream (or the
        /// connection) to go away. Every terminal transition of a stream wakes this wait, so an upload never sleeps
        /// through a reset, a GOAWAY rejection or a connection shutdown.
        /// </summary>
        private async Task WaitForSendWindowAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            using var waitSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);

            if (AsyncTimeouts.IsEnabled(wait))
            {
                waitSource.CancelAfter(wait);
            }

            try
            {
                await sendWindowSignal.WaitAsync(waitSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested &&
                                                     !cancellationToken.IsCancellationRequested)
            {
                // The connection was closed while the upload was waiting: report the connection, not a cancellation
                // nobody asked for.
                ThrowIfClosed();
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Only the inactivity period elapsed. The caller re-checks whether it made progress and throws the
                // TimeoutException itself, which keeps the two failure modes distinguishable.
            }
        }

        /// <summary>
        /// Waits for the response of <paramref name="stream"/>.
        /// <para>
        /// <paramref name="inactivityTimeout"/> is an inactivity timeout, not a deadline: the wait is broken into
        /// periods, and every period that saw bytes arrive on the connection starts a new one. A response that is
        /// delivered slowly (even over many inactivity periods) therefore completes normally, while a server that
        /// stops sending fails the request with <see cref="TimeoutException"/> and leaves the connection's other
        /// streams untouched. Cancelling <paramref name="cancellationToken"/> still surfaces as
        /// <see cref="OperationCanceledException"/>.
        /// </para>
        /// </summary>
        private async Task<Http2Response> AwaitResponseAsync(Http2Stream stream, TimeSpan inactivityTimeout,
            CancellationToken cancellationToken)
        {
            var completion = stream.Completion.Task;

            if (!AsyncTimeouts.IsEnabled(inactivityTimeout))
            {
                return await completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            long observed = Volatile.Read(ref activity);

            while (true)
            {
                var period = Task.Delay(inactivityTimeout, cancellationToken);
                var winner = await Task.WhenAny(completion, period).ConfigureAwait(false);

                if (ReferenceEquals(winner, completion))
                {
                    return await completion.ConfigureAwait(false);
                }

                // The period elapsed (or the caller cancelled); awaiting it propagates the caller's cancellation
                // untouched and returns normally when only time passed.
                await period.ConfigureAwait(false);

                long current = Volatile.Read(ref activity);

                if (current == observed)
                {
                    // The server made no progress at all for a whole inactivity period: this connection is not
                    // answering, so no new stream should be put on it, but the streams already running are kept.
                    MarkUnresponsive();

                    throw new TimeoutException(
                        $"The server made no progress on the HTTP/2 stream within {inactivityTimeout}.");
                }

                observed = current;
            }
        }

        /// <summary>
        /// Stops putting new streams on this connection without touching the streams it already carries.
        /// </summary>
        private void MarkUnresponsive()
        {
            lock (sync)
            {
                unresponsive = true;
            }
        }

        private void OnReadProgress() => Interlocked.Increment(ref activity);

        /// <summary>
        /// Wakes everything that watches the stream table after a stream was completed, failed or reset: a request
        /// waiting for a free stream slot, and an upload waiting for flow control credit of the stream that may just
        /// have been dropped.
        /// </summary>
        private void SignalStreamTableChanged()
        {
            sendWindowSignal.SignalAll();
            streamSlotSignal.SignalAll();
        }

        /// <summary>
        /// Cancels a stream and tells the server about it. Best effort: the connection may already be gone.
        /// </summary>
        private async Task ResetStreamAsync(Http2Stream stream)
        {
            bool send = false;
            bool drained;

            lock (sync)
            {
                if (!stream.Completed && streams.Remove(stream.Id))
                {
                    stream.Completed = true;
                    send = state != Http2ConnectionState.Closed;

                    if (send)
                    {
                        writer.AppendRstStream(stream.Id, Http2ErrorCode.Cancel);
                    }

                    // A stream that is removed must always signal its completion, otherwise every operation that
                    // waits for it (the response wait, an upload waiting for credit) would wait forever.
                    stream.Completion.TrySetException(new Http2Exception(Http2ErrorCode.Cancel,
                        "The stream was cancelled by the client.",
                        isConnectionError: false, streamId: stream.Id));
                }

                // A draining connection closes as soon as its last stream is done. A connection that stopped making
                // progress is also closed at that point: it can never carry a new stream again, so keeping it open
                // would only hold the socket and the read lease without serving anything.
                drained = IsDrainCompletedCore() || (unresponsive && streams.Count == 0);
            }

            SignalStreamTableChanged();

            if (drained)
            {
                // The last stream of a draining connection is gone: stop the reader, which releases the lease.
                CancelLifetime();
            }

            if (!send)
            {
                return;
            }

            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The stream is already gone; failing to send RST_STREAM must not hide the original exception.
            }
        }

        #endregion

        #region Writing

        private ValueTask FlushAsync(CancellationToken cancellationToken)
            => FlushAsync(Timeout.InfiniteTimeSpan, cancellationToken);

        /// <summary>
        /// Writes the pending frames to the transport.
        /// <para>
        /// <paramref name="inactivityTimeout"/> bounds the write and the flush, so a peer that stopped reading the
        /// connection cannot block the writer (and with it every upload) forever. A timeout leaves the frame stream in
        /// an unknown state, so the connection is closed instead of being reused.
        /// </para>
        /// </summary>
        private async ValueTask FlushAsync(TimeSpan inactivityTimeout, CancellationToken cancellationToken)
        {
            bool hasPending;

            lock (sync)
            {
                hasPending = writer.Length > 0;
            }

            if (!hasPending)
            {
                return;
            }

            // Closing the connection has to abort a write that is stuck on a peer which stopped reading, otherwise the
            // writer would keep the socket alive forever.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            TransportLease lease = await transport.AcquireWriteAsync(linked.Token).ConfigureAwait(false);

            using (lease)
            {
                byte[] pending;

                lock (sync)
                {
                    if (writer.Length == 0)
                    {
                        // Another thread flushed our frames together with its own.
                        return;
                    }

                    pending = writer.TakePending();
                }

                try
                {
                    await lease.WriteAsync(pending, inactivityTimeout, linked.Token).ConfigureAwait(false);
                    await lease.FlushAsync(inactivityTimeout, linked.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A failed or cancelled write leaves the frame stream in an unknown state, so the whole
                    // connection is unusable (this is why this is not a per-stream failure).
                    CloseConnection(ex is OperationCanceledException
                        ? new IOException("The HTTP/2 connection was closed while a write was pending.", ex)
                        : ex);

                    throw;
                }
            }
        }

        private void AppendConnectionPreface()
        {
            writer.AppendRaw(ConnectionPreface);

            // SETTINGS. The order is the one browsers use.
            Span<byte> settings = stackalloc byte[6 * 5];
            int count = 0;

            WriteSetting(settings, count++, Http2SettingId.HeaderTableSize, options.HeaderTableSize);
            WriteSetting(settings, count++, Http2SettingId.EnablePush, 0);
            WriteSetting(settings, count++, Http2SettingId.InitialWindowSize, options.InitialStreamWindowSize);
            if (options.MaxFrameSize != 16384)
            {
                WriteSetting(settings, count++, Http2SettingId.MaxFrameSize, options.MaxFrameSize);
            }
            WriteSetting(settings, count++, Http2SettingId.MaxHeaderListSize, options.MaxHeaderListSize);

            writer.Append(Http2FrameType.Settings, Http2FrameFlags.None, 0, settings.Slice(0, count * 6));

            // The connection window can't be set through SETTINGS, only grown with WINDOW_UPDATE
            if (options.InitialConnectionWindowSize > DefaultWindowSize)
            {
                writer.AppendWindowUpdate(0, options.InitialConnectionWindowSize - DefaultWindowSize);
            }
        }

        private static void WriteSetting(Span<byte> settings, int index, Http2SettingId id, long value)
        {
            var entry = settings.Slice(index * 6, 6);
            BinaryPrimitives.WriteUInt16BigEndian(entry, (ushort)id);
            BinaryPrimitives.WriteUInt32BigEndian(entry.Slice(2), (uint)value);
        }

        private void AppendHeaderBlock(int streamId, byte[] block, bool endStream)
        {
            // A header block that doesn't fit into one frame continues in CONTINUATION frames
            int offset = 0;
            bool first = true;

            do
            {
                int length = Math.Min(peerMaxFrameSize, block.Length - offset);
                bool last = offset + length >= block.Length;

                var flags = last ? Http2FrameFlags.EndHeaders : Http2FrameFlags.None;
                if (first && endStream)
                {
                    flags |= Http2FrameFlags.EndStream;
                }

                writer.Append(first ? Http2FrameType.Headers : Http2FrameType.Continuation, flags, streamId,
                    block.AsSpan(offset, length));

                offset += length;
                first = false;
            }
            while (offset < block.Length);
        }

        // Appends as many DATA frames as the flow control windows currently allow
        private void AppendDataFrames(Http2Stream stream, byte[]? body)
        {
            if (body == null || stream.RequestEnded)
            {
                return;
            }

            while (stream.DataOffset < body.Length)
            {
                long allowed = Math.Min(Math.Min(connectionSendWindow, stream.SendWindow), peerMaxFrameSize);
                if (allowed <= 0)
                {
                    return; // wait for a WINDOW_UPDATE
                }

                int length = (int)Math.Min(allowed, body.Length - stream.DataOffset);
                bool last = stream.DataOffset + length == body.Length;

                writer.Append(Http2FrameType.Data, last ? Http2FrameFlags.EndStream : Http2FrameFlags.None,
                    stream.Id, body.AsSpan(stream.DataOffset, length));

                stream.DataOffset += length;
                connectionSendWindow -= length;
                stream.SendWindow -= length;

                if (last)
                {
                    stream.RequestEnded = true;
                }
            }
        }

        private async Task TrySendGoAwayAsync(Http2ErrorCode errorCode)
        {
            try
            {
                lock (sync)
                {
                    writer.AppendGoAway((nextStreamId - 2) & 0x7FFFFFFF, errorCode);
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Best effort: the connection is about to be closed anyway.
            }
        }

        #endregion

        #region Reading

        private async Task ReadLoopAsync()
        {
            TransportLease? lease = null;

            try
            {
                // The read lease is held for the whole lifetime of the connection: this is the single reader.
                lease = await transport.AcquireReadAsync(lifetime.Token).ConfigureAwait(false);
                var reader = new Http2FrameReader(lease, OnReadProgress);

                while (true)
                {
                    Http2Frame frame;

                    try
                    {
                        frame = await reader.ReadAsync(options.MaxFrameSize, lifetime.Token).ConfigureAwait(false);
                    }
                    catch (EndOfStreamException ex)
                    {
                        throw new IOException("The server closed the HTTP/2 connection.", ex);
                    }

                    bool keepReading;

                    try
                    {
                        keepReading = await DispatchAsync(reader, frame).ConfigureAwait(false);
                    }
                    catch (Http2Exception ex) when (!ex.IsConnectionError)
                    {
                        // RFC 9113, 5.4.2: a stream error affects exactly one stream. The failing stream is reported
                        // to its request with RST_STREAM, every other stream (and the connection) keeps running.
                        keepReading = await FailStreamWithResetAsync(ex).ConfigureAwait(false);
                    }

                    if (!keepReading || IsDrainCompleted())
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The connection is being closed on purpose.
            }
            catch (Http2Exception ex) when (ex.IsConnectionError)
            {
                await TrySendGoAwayAsync(ex.ErrorCode).ConfigureAwait(false);
                CloseConnection(ex);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CloseConnection(ex is IOException ? ex : new IOException("The HTTP/2 read loop failed.", ex));
            }
            finally
            {
                // Releasing the lease before closing the connection is what lets the pool dispose the transport
                // without stealing a read that the reader still owns.
                lease?.Dispose();
                CloseConnection(new IOException("The HTTP/2 connection was closed."));
            }
        }

        private async Task<bool> DispatchAsync(Http2FrameReader reader, Http2Frame frame)
        {
            bool flush = false;
            bool keepReading = true;

            switch (frame.Type)
            {
                case Http2FrameType.Settings:
                    flush = HandleSettings(frame);
                    break;

                case Http2FrameType.Ping:
                    flush = HandlePing(frame);
                    break;

                case Http2FrameType.WindowUpdate:
                    HandleWindowUpdate(frame);
                    break;

                case Http2FrameType.Headers:
                {
                    var block = await ReadHeaderBlockAsync(reader, frame).ConfigureAwait(false);
                    List<KeyValuePair<string, string>> fields;

                    lock (sync)
                    {
                        // Every header block must be decoded, in order, to keep the HPACK dynamic table in sync.
                        fields = hpack.Decode(block);
                    }

                    flush = HandleHeaders(frame.StreamId, fields, frame.Has(Http2FrameFlags.EndStream));
                    break;
                }

                case Http2FrameType.Data:
                    flush = HandleData(frame);
                    break;

                case Http2FrameType.RstStream:
                    HandleRstStream(frame);
                    break;

                case Http2FrameType.PushPromise:
                    throw ConnectionError(Http2ErrorCode.ProtocolError,
                        "Received PUSH_PROMISE although server push is disabled.");

                case Http2FrameType.GoAway:
                    keepReading = HandleGoAway(frame);
                    break;

                case Http2FrameType.Continuation:
                    throw ConnectionError(Http2ErrorCode.ProtocolError,
                        "Received CONTINUATION without a preceding HEADERS frame.");

                case Http2FrameType.Priority:
                default:
                    break; // PRIORITY is deprecated, unknown frame types must be ignored
            }

            if (flush)
            {
                await FlushAsync(lifetime.Token).ConfigureAwait(false);
            }

            return keepReading;
        }

        /// <summary>
        /// Reports a stream level error to its stream only: the stream is failed and reset, and the connection is
        /// left untouched so unrelated streams keep making progress.
        /// </summary>
        private async Task<bool> FailStreamWithResetAsync(Http2Exception error)
        {
            bool found = false;

            lock (sync)
            {
                if (state != Http2ConnectionState.Closed && error.StreamId != 0 &&
                    streams.TryGetValue(error.StreamId, out var stream))
                {
                    FailStreamCore(stream, error);

                    // Tell the server that the stream is over, so it stops sending frames for it.
                    writer.AppendRstStream(error.StreamId, error.ErrorCode);
                    found = true;
                }
            }

            if (found)
            {
                SignalStreamTableChanged();

                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await FlushAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // The stream error is already reported to its request; a broken connection ends the read loop.
                }
            }

            return !IsClosed;
        }

        private async Task<byte[]> ReadHeaderBlockAsync(Http2FrameReader reader, Http2Frame frame)
        {
            using var block = new MemoryStream();
            block.Write(GetHeaderBlockFragment(frame));

            bool endHeaders = frame.Has(Http2FrameFlags.EndHeaders);
            while (!endHeaders)
            {
                var continuation = await reader.ReadAsync(options.MaxFrameSize, lifetime.Token).ConfigureAwait(false);

                if (continuation.Type != Http2FrameType.Continuation || continuation.StreamId != frame.StreamId)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError,
                        "Expected CONTINUATION after HEADERS without END_HEADERS.");
                }

                block.Write(continuation.Payload);
                endHeaders = continuation.Has(Http2FrameFlags.EndHeaders);

                if (block.Length > (long)options.MaxHeaderListSize * 2)
                {
                    throw ConnectionError(Http2ErrorCode.EnhanceYourCalm, "The response header block is too large.");
                }
            }

            return block.ToArray();
        }

        // The part of a HEADERS frame that holds header block data (without padding and priority fields)
        private static ReadOnlySpan<byte> GetHeaderBlockFragment(Http2Frame frame)
        {
            var payload = frame.Payload.AsSpan();
            int offset = 0;
            int padLength = 0;

            if (frame.Has(Http2FrameFlags.Padded))
            {
                if (payload.Length < 1)
                {
                    throw ConnectionError(Http2ErrorCode.FrameSizeError, "Padded HEADERS frame without pad length.");
                }

                padLength = payload[0];
                offset = 1;
            }

            if (frame.Has(Http2FrameFlags.Priority))
            {
                offset += 5; // stream dependency (4) + weight (1), not used
            }

            int fragmentLength = payload.Length - offset - padLength;
            if (fragmentLength < 0)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, "HEADERS padding/priority is larger than the frame.");
            }

            return payload.Slice(offset, fragmentLength);
        }

        private bool HandleSettings(Http2Frame frame)
        {
            if (frame.StreamId != 0)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, "SETTINGS on a stream other than 0.");
            }

            if (frame.Has(Http2FrameFlags.Ack))
            {
                if (frame.Payload.Length != 0)
                {
                    throw ConnectionError(Http2ErrorCode.FrameSizeError, "SETTINGS ack with a payload.");
                }

                return false;
            }

            if (frame.Payload.Length % 6 != 0)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "SETTINGS length is not a multiple of 6.");
            }

            lock (sync)
            {
                var payload = frame.Payload.AsSpan();

                for (int i = 0; i < payload.Length; i += 6)
                {
                    var id = (Http2SettingId)BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(i));
                    uint value = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(i + 2));

                    switch (id)
                    {
                        case Http2SettingId.EnablePush:
                            if (value > 1)
                            {
                                throw ConnectionError(Http2ErrorCode.ProtocolError, "Invalid SETTINGS_ENABLE_PUSH.");
                            }
                            break;

                        case Http2SettingId.InitialWindowSize:
                            if (value > int.MaxValue)
                            {
                                throw ConnectionError(Http2ErrorCode.FlowControlError,
                                    "Invalid SETTINGS_INITIAL_WINDOW_SIZE.");
                            }

                            // A change applies to all open streams (and may make the window negative)
                            int delta = (int)value - peerInitialWindowSize;
                            peerInitialWindowSize = (int)value;

                            foreach (var stream in streams.Values)
                            {
                                stream.SendWindow += delta;

                                if (stream.SendWindow > int.MaxValue)
                                {
                                    throw ConnectionError(Http2ErrorCode.FlowControlError, "Stream window overflow.");
                                }
                            }
                            break;

                        case Http2SettingId.MaxFrameSize:
                            if (value < 16384 || value > 16_777_215)
                            {
                                throw ConnectionError(Http2ErrorCode.ProtocolError, "Invalid SETTINGS_MAX_FRAME_SIZE.");
                            }

                            peerMaxFrameSize = (int)value;
                            break;

                        case Http2SettingId.MaxConcurrentStreams:
                            // 0 would mean "no new stream", which can only be honoured by waiting forever; treating
                            // it as 1 lets a request through and makes the server reject it explicitly if it wants.
                            peerMaxConcurrentStreams = value == 0 ? 1 : (int)Math.Min(value, int.MaxValue);
                            break;

                        // HeaderTableSize: request headers use only the static table (see HPackCodec).
                        // MaxHeaderListSize: irrelevant for the small request header lists we send.
                        // Unknown settings must be ignored.
                        default:
                            break;
                    }
                }

                writer.Append(Http2FrameType.Settings, Http2FrameFlags.Ack, 0, ReadOnlySpan<byte>.Empty);
                settingsReceived = true;
            }

            settingsSignal.SignalAll();
            sendWindowSignal.SignalAll();
            streamSlotSignal.SignalAll();

            return true;
        }

        private bool HandlePing(Http2Frame frame)
        {
            if (frame.StreamId != 0)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, "PING on a stream other than 0.");
            }

            if (frame.Payload.Length != 8)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "PING must be 8 bytes long.");
            }

            if (frame.Has(Http2FrameFlags.Ack))
            {
                return false;
            }

            lock (sync)
            {
                writer.Append(Http2FrameType.Ping, Http2FrameFlags.Ack, 0, frame.Payload);
            }

            return true;
        }

        private void HandleWindowUpdate(Http2Frame frame)
        {
            if (frame.Payload.Length != 4)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "WINDOW_UPDATE must be 4 bytes long.");
            }

            uint increment = BinaryPrimitives.ReadUInt32BigEndian(frame.Payload) & 0x7FFFFFFF;

            if (increment == 0)
            {
                if (frame.StreamId == 0)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError, "WINDOW_UPDATE with an increment of 0.");
                }

                // A zero increment on a stream is a stream error: it must not close the connection (RFC 9113, 6.9).
                throw new Http2Exception(Http2ErrorCode.ProtocolError, "WINDOW_UPDATE with an increment of 0.",
                    isConnectionError: false, streamId: frame.StreamId);
            }

            lock (sync)
            {
                if (frame.StreamId == 0)
                {
                    connectionSendWindow += increment;

                    if (connectionSendWindow > int.MaxValue)
                    {
                        throw ConnectionError(Http2ErrorCode.FlowControlError, "Connection window overflow.");
                    }
                }
                else if (streams.TryGetValue(frame.StreamId, out var stream))
                {
                    stream.SendWindow += increment;

                    if (stream.SendWindow > int.MaxValue)
                    {
                        // Flow control is enforced per stream, so this only breaks this stream.
                        throw new Http2Exception(Http2ErrorCode.FlowControlError, "Stream window overflow.",
                            isConnectionError: false, streamId: frame.StreamId);
                    }
                }
                else if (GetStreamStateCore(frame.StreamId) == StreamState.Idle)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError,
                        $"Received WINDOW_UPDATE for idle stream {frame.StreamId}.");
                }
                // else: a stream that is already closed: a late WINDOW_UPDATE is harmless, ignore it
            }

            sendWindowSignal.SignalAll();
        }

        private bool HandleData(Http2Frame frame)
        {
            bool windowUpdate = false;
            bool completed = false;

            lock (sync)
            {
                var payload = frame.Payload.AsSpan();
                var streamState = GetStreamStateCore(frame.StreamId);

                if (streamState == StreamState.Idle)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError,
                        $"Received DATA for idle stream {frame.StreamId}.");
                }

                // Flow control counts the whole payload, padding included, and it always has to be given back:
                // a frame of a stream we already closed still consumes connection window (RFC 9113, 6.9).
                // Otherwise the window would shrink permanently and every other stream would stall.
                connectionReceiveUnacked += payload.Length;

                if (streamState == StreamState.Closed)
                {
                    // A late frame of a stream that already completed or was reset. Its id stays known for the whole
                    // lifetime of the connection, so it is discarded instead of being treated as a protocol error.
                    windowUpdate = AppendWindowUpdatesCore();
                }
                else
                {
                    var stream = streams[frame.StreamId];

                    if (!stream.FinalHeadersReceived)
                    {
                        throw ConnectionError(Http2ErrorCode.ProtocolError, "Received DATA before the response headers.");
                    }

                    var data = payload;

                    if (frame.Has(Http2FrameFlags.Padded))
                    {
                        if (payload.Length == 0)
                        {
                            throw ConnectionError(Http2ErrorCode.FrameSizeError, "Padded DATA frame without pad length.");
                        }

                        int padLength = payload[0];
                        if (padLength > payload.Length - 1)
                        {
                            throw ConnectionError(Http2ErrorCode.ProtocolError, "DATA padding is larger than the frame.");
                        }

                        data = payload.Slice(1, payload.Length - 1 - padLength);
                    }

                    if (stream.ReadBody)
                    {
                        stream.Body!.Write(data);
                    }

                    if (frame.Has(Http2FrameFlags.EndStream))
                    {
                        CompleteStreamCore(stream, BuildResponse(stream));
                        completed = true;
                    }
                    else
                    {
                        stream.ReceiveUnacked += payload.Length;
                    }

                    windowUpdate = AppendWindowUpdatesCore();
                }
            }

            if (completed)
            {
                SignalStreamTableChanged();
            }

            return windowUpdate;
        }

        // Gives consumed window back to the server, in batches
        private bool AppendWindowUpdatesCore()
        {
            bool pending = false;

            if (connectionReceiveUnacked > 0 && connectionReceiveUnacked >= options.InitialConnectionWindowSize / 2)
            {
                writer.AppendWindowUpdate(0, connectionReceiveUnacked);
                connectionReceiveUnacked = 0;
                pending = true;
            }

            foreach (var stream in streams.Values)
            {
                if (stream.ReceiveUnacked > 0 && stream.ReceiveUnacked >= options.InitialStreamWindowSize / 2)
                {
                    writer.AppendWindowUpdate(stream.Id, stream.ReceiveUnacked);
                    stream.ReceiveUnacked = 0;
                    pending = true;
                }
            }

            return pending;
        }

        private bool HandleHeaders(int streamId, List<KeyValuePair<string, string>> fields, bool endStream)
        {
            bool reset = false;
            bool completed = false;

            lock (sync)
            {
                if (!streams.TryGetValue(streamId, out var stream))
                {
                    if (GetStreamStateCore(streamId) == StreamState.Closed)
                    {
                        // HPACK was kept in sync above; a late header block of a finished stream is ignored.
                        return false;
                    }

                    throw ConnectionError(Http2ErrorCode.ProtocolError, $"Received HEADERS for idle stream {streamId}.");
                }

                if (stream.FinalHeadersReceived)
                {
                    // Trailers. They were decoded to keep HPACK in sync but are not exposed.
                    if (!endStream)
                    {
                        throw ConnectionError(Http2ErrorCode.ProtocolError, "Trailing HEADERS without END_STREAM.");
                    }

                    CompleteStreamCore(stream, BuildResponse(stream));
                    completed = true;
                }
                else
                {
                    int? status = null;
                    var headers = new List<KeyValuePair<string, string>>(fields.Count);

                    foreach (var field in fields)
                    {
                        if (field.Key.StartsWith(':'))
                        {
                            if (field.Key != ":status" || status != null)
                            {
                                throw ConnectionError(Http2ErrorCode.ProtocolError,
                                    $"Unexpected pseudo-header '{field.Key}' in the response.");
                            }

                            if (!int.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                            {
                                throw ConnectionError(Http2ErrorCode.ProtocolError, $"Invalid :status '{field.Value}'.");
                            }

                            status = parsed;
                        }
                        else
                        {
                            headers.Add(field);
                        }
                    }

                    if (status is null or < 100 or > 599 or 101)
                    {
                        throw ConnectionError(Http2ErrorCode.ProtocolError,
                            $"Missing or invalid :status ({status?.ToString() ?? "none"}).");
                    }

                    if (status < 200)
                    {
                        // Informational response (100 Continue, 103 Early Hints): the final response follows
                        if (endStream)
                        {
                            throw ConnectionError(Http2ErrorCode.ProtocolError, "Informational response with END_STREAM.");
                        }
                    }
                    else
                    {
                        stream.FinalHeadersReceived = true;
                        stream.Status = status.Value;
                        stream.Headers = headers;
                        stream.Body = new MemoryStream();

                        if (endStream)
                        {
                            CompleteStreamCore(stream, BuildResponse(stream));
                            completed = true;
                        }
                        else if (!stream.ReadBody)
                        {
                            // The caller is only interested in the headers: cancel the stream right away.
                            stream.Completed = true;
                            streams.Remove(stream.Id);
                            stream.Completion.TrySetResult(BuildResponse(stream));
                            writer.AppendRstStream(stream.Id, Http2ErrorCode.Cancel);
                            completed = true;
                            reset = true;
                        }
                    }
                }
            }

            if (completed)
            {
                SignalStreamTableChanged();
            }

            return reset;
        }

        private void HandleRstStream(Http2Frame frame)
        {
            if (frame.StreamId == 0)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, "RST_STREAM on stream 0.");
            }

            if (frame.Payload.Length != 4)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "RST_STREAM must be 4 bytes long.");
            }

            var code = (Http2ErrorCode)BinaryPrimitives.ReadUInt32BigEndian(frame.Payload);

            lock (sync)
            {
                if (streams.TryGetValue(frame.StreamId, out var stream))
                {
                    // REFUSED_STREAM is the one reset that guarantees the request never ran.
                    FailStreamCore(stream, new Http2Exception(code, "The server reset the stream.",
                        isConnectionError: false, streamId: frame.StreamId,
                        isRetryable: code == Http2ErrorCode.RefusedStream));
                }
                else if (GetStreamStateCore(frame.StreamId) == StreamState.Idle)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError,
                        $"Received RST_STREAM for idle stream {frame.StreamId}.");
                }
            }

            SignalStreamTableChanged();
        }

        private bool HandleGoAway(Http2Frame frame)
        {
            if (frame.StreamId != 0)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, "GOAWAY on a stream other than 0.");
            }

            if (frame.Payload.Length < 8)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "GOAWAY is shorter than 8 bytes.");
            }

            int lastStreamId = (int)(BinaryPrimitives.ReadUInt32BigEndian(frame.Payload) & 0x7FFFFFFF);
            var code = (Http2ErrorCode)BinaryPrimitives.ReadUInt32BigEndian(frame.Payload.AsSpan(4));

            bool keepReading;

            lock (sync)
            {
                if (state == Http2ConnectionState.Closed)
                {
                    return false;
                }

                // Accepting -> Draining. The connection is deliberately not closed here: the streams the server
                // accepted keep running and only the drain completion closes it.
                state = Http2ConnectionState.Draining;
                goAwayLastStreamId = Math.Min(goAwayLastStreamId, lastStreamId);

                foreach (var id in streams.Keys.ToArray())
                {
                    if (id <= goAwayLastStreamId || !streams.TryGetValue(id, out var stream))
                    {
                        continue;
                    }

                    // The server processed no frame of this stream, so the request provably did not run and may be
                    // sent again on another connection (RFC 9113, 6.8). No retry policy is applied here.
                    FailStreamCore(stream, new Http2Exception(code,
                        $"The server sent GOAWAY (last stream id {goAwayLastStreamId}) without processing stream {id}.",
                        isConnectionError: false, streamId: id, isRetryable: true));
                }

                // Streams the server accepted (ids up to the last stream id) may still complete; if there is none,
                // the drain is already complete and the reader stops right away.
                keepReading = streams.Count > 0;
            }

            SignalStreamTableChanged();
            return keepReading;
        }

        #endregion

        #region Stream completion

        private static Http2Response BuildResponse(Http2Stream stream)
            => new()
            {
                Status = stream.Status,
                Headers = stream.Headers,
                Body = stream.ReadBody ? stream.Body : null
            };

        /// <summary>
        /// The stream space of a client connection is the increasing sequence of odd ids it allocates, so the id alone
        /// tells whether a frame belongs to an open, a closed or a never used stream. Deriving this from
        /// <see cref="nextStreamId"/> keeps the answer correct for the whole lifetime of the connection, which a
        /// bounded set of remembered ids cannot (a full set would have to forget ids and turn late frames of closed
        /// streams into connection errors).
        /// </summary>
        private StreamState GetStreamStateCore(int streamId)
        {
            if (streamId <= 0 || (streamId & 1) == 0)
            {
                // Stream 0 carries the connection itself; even ids are server-initiated streams, which this client
                // never allows (SETTINGS_ENABLE_PUSH = 0).
                return StreamState.Idle;
            }

            if (streams.ContainsKey(streamId))
            {
                return StreamState.Open;
            }

            return streamId < nextStreamId ? StreamState.Closed : StreamState.Idle;
        }

        private void CompleteStreamCore(Http2Stream stream, Http2Response response)
        {
            if (stream.Completed)
            {
                return;
            }

            stream.Completed = true;
            streams.Remove(stream.Id);
            stream.Completion.TrySetResult(response);
        }

        private void FailStreamCore(Http2Stream stream, Exception reason)
        {
            if (stream.Completed)
            {
                return;
            }

            stream.Completed = true;
            streams.Remove(stream.Id);
            stream.Completion.TrySetException(reason);
        }

        private void FailStreamsCore(Exception reason)
        {
            foreach (var stream in streams.Values)
            {
                if (!stream.Completed)
                {
                    stream.Completed = true;
                    stream.Completion.TrySetException(reason);
                }
            }

            streams.Clear();
        }

        /// <summary>
        /// Whether a draining connection has nothing left to serve. The read loop uses this to stop as soon as the
        /// last stream of a GOAWAY connection is done, which releases the read lease and closes the connection.
        /// </summary>
        private bool IsDrainCompleted()
        {
            lock (sync)
            {
                return IsDrainCompletedCore();
            }
        }

        private bool IsDrainCompletedCore()
            => state == Http2ConnectionState.Closed ||
               (state == Http2ConnectionState.Draining && streams.Count == 0);

        #endregion

        #region Lifetime

        private void CloseConnection(Exception reason)
        {
            bool raise;

            lock (sync)
            {
                raise = state != Http2ConnectionState.Closed;
                if (raise)
                {
                    closeReason = reason;
                }

                state = Http2ConnectionState.Closed;
                FailStreamsCore(closeReason ?? reason);
            }

            settingsSignal.SignalAll();
            sendWindowSignal.SignalAll();
            streamSlotSignal.SignalAll();
            CancelLifetime();

            if (raise)
            {
                Closed?.Invoke(this);
            }
        }

        /// <summary>
        /// Aborts the pending frame read so the reader exits and releases its lease, without closing the connection
        /// from inside a frame handler.
        /// </summary>
        private void CancelLifetime()
        {
            try
            {
                lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ThrowIfClosed()
        {
            if (state == Http2ConnectionState.Closed)
            {
                throw new IOException("The HTTP/2 connection is closed.",
                    closeReason ?? new IOException("The connection is no longer usable."));
            }
        }

        private async Task WaitForSettingsAsync(TimeSpan inactivityTimeout, CancellationToken cancellationToken)
        {
            lock (sync)
            {
                if (settingsReceived)
                {
                    return;
                }
            }

            // The SETTINGS frame is the first thing the server has to send, so waiting for it is bounded by the same
            // inactivity timeout as any other response; the protocol's own safeguard only applies when the caller
            // disabled the timeout.
            TimeSpan wait = AsyncTimeouts.IsEnabled(inactivityTimeout) ? inactivityTimeout : SettingsTimeout;

            using var timeout = new CancellationTokenSource(wait);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, lifetime.Token);

            while (true)
            {
                lock (sync)
                {
                    if (settingsReceived)
                    {
                        return;
                    }

                    ThrowIfClosed();
                }

                try
                {
                    await settingsSignal.WaitAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested &&
                                                         !cancellationToken.IsCancellationRequested &&
                                                         !lifetime.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"The server did not send its HTTP/2 SETTINGS frame within {wait}.");
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested &&
                                                         !cancellationToken.IsCancellationRequested)
                {
                    // The connection was closed while we were waiting for the server's SETTINGS frame.
                    ThrowIfClosed();
                    throw;
                }
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            CloseConnection(new IOException("The HTTP/2 connection was closed by the client."));
        }

        #endregion

        private static Http2Exception ConnectionError(Http2ErrorCode code, string message)
            => new(code, message, isConnectionError: true);
    }
}
