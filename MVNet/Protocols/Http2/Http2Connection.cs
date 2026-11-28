using System.Buffers.Binary;
using System.Globalization;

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
        /// Receives the bytes of the initial flight (connection preface, settings, headers and first data).
        /// </summary>
        public Action<byte[]>? RawSink { get; init; }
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
    /// A client side HTTP/2 connection (RFC 9113) that carries exactly one request, on stream 1.
    /// <para>
    /// This matches how <see cref="FetchClient"/> works (one connection per request). Frames are read and written
    /// sequentially by the caller, so no locking is needed. Supporting several concurrent streams would mean
    /// replacing the single-stream state below with a stream table, a dedicated read loop and a write lock.
    /// </para>
    /// </summary>
    internal sealed class Http2Connection
    {
        private const int StreamId = 1;
        private const int DefaultWindowSize = 65535;

        private static ReadOnlySpan<byte> ConnectionPreface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;

        private readonly Http2Options options;
        private readonly TimeSpan readTimeout;
        private readonly Http2FrameReader reader;
        private readonly Http2FrameWriter writer;
        private readonly HPackCodec hpack;

        // Limits announced by the server. Until its SETTINGS frame arrives the protocol defaults apply.
        private int peerMaxFrameSize = 16384;
        private int peerInitialWindowSize = DefaultWindowSize;

        // Flow control of what we send
        private long connectionSendWindow = DefaultWindowSize;
        private long streamSendWindow = DefaultWindowSize;

        // Flow control of what we receive: bytes consumed but not yet given back with a WINDOW_UPDATE
        private long connectionReceiveUnacked;
        private long streamReceiveUnacked;

        // Request state
        private byte[]? requestBody;
        private int requestBodyOffset;
        private bool requestEnded;

        // Response state
        private bool finalHeadersReceived;
        private bool responseEnded;
        private int responseStatus;
        private List<KeyValuePair<string, string>> responseHeaders = new();
        private MemoryStream? responseBody;

        public Http2Connection(Stream stream, Http2Options options, TimeSpan readTimeout)
        {
            options.Validate();

            this.options = options;
            this.readTimeout = readTimeout;
            reader = new Http2FrameReader(stream);
            writer = new Http2FrameWriter(stream);
            hpack = new HPackCodec(options.HeaderTableSize, options.MaxHeaderListSize);
        }

        /// <summary>
        /// Performs the HTTP/2 handshake, sends the request and receives the complete response.
        /// </summary>
        public async Task<Http2Response> SendAsync(Http2Request request, CancellationToken cancellationToken)
        {
            try
            {
                // Everything we have to say goes out in a single write: preface, settings, headers
                // and (as far as the default flow control window allows) the body.
                AppendConnectionPreface();
                AppendRequest(request);
                request.RawSink?.Invoke(writer.PeekPending());
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

                while (!responseEnded)
                {
                    var frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                    await HandleFrameAsync(frame, request, cancellationToken).ConfigureAwait(false);

                    if (finalHeadersReceived && !request.ReadBody && !responseEnded)
                    {
                        // The caller is only interested in the headers
                        writer.AppendRstStream(StreamId, Http2ErrorCode.Cancel);
                        break;
                    }

                    // Control frames (acks, window updates) produced above, and body data that
                    // a WINDOW_UPDATE / SETTINGS may have unblocked, go out together.
                    AppendRequestBody();
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Http2Exception ex) when (ex.IsConnectionError)
            {
                await TrySendGoAwayAsync(ex.ErrorCode).ConfigureAwait(false);
                throw;
            }

            // This connection carries a single request, so say goodbye instead of leaving it open.
            await TrySendGoAwayAsync(Http2ErrorCode.NoError).ConfigureAwait(false);

            return new Http2Response
            {
                Status = responseStatus,
                Headers = responseHeaders,
                Body = responseBody
            };
        }

        #region Sending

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

        private void AppendRequest(Http2Request request)
        {
            var block = hpack.Encode(request.Headers);

            requestBody = request.Body is { Length: > 0 } ? request.Body : null;
            requestEnded = requestBody == null;

            // A header block that doesn't fit into one frame continues in CONTINUATION frames
            int offset = 0;
            bool first = true;
            do
            {
                int length = Math.Min(peerMaxFrameSize, block.Length - offset);
                bool last = offset + length >= block.Length;

                var flags = last ? Http2FrameFlags.EndHeaders : Http2FrameFlags.None;
                if (first && requestEnded)
                {
                    flags |= Http2FrameFlags.EndStream;
                }

                writer.Append(first ? Http2FrameType.Headers : Http2FrameType.Continuation, flags, StreamId,
                    block.AsSpan(offset, length));

                offset += length;
                first = false;
            }
            while (offset < block.Length);

            AppendRequestBody();
        }

        // Appends as many DATA frames as the flow control windows currently allow
        private void AppendRequestBody()
        {
            if (requestEnded || requestBody == null)
            {
                return;
            }

            while (requestBodyOffset < requestBody.Length)
            {
                long allowed = Math.Min(Math.Min(connectionSendWindow, streamSendWindow), peerMaxFrameSize);
                if (allowed <= 0)
                {
                    return; // wait for a WINDOW_UPDATE
                }

                int length = (int)Math.Min(allowed, requestBody.Length - requestBodyOffset);
                bool last = requestBodyOffset + length == requestBody.Length;

                writer.Append(Http2FrameType.Data, last ? Http2FrameFlags.EndStream : Http2FrameFlags.None, StreamId,
                    requestBody.AsSpan(requestBodyOffset, length));

                requestBodyOffset += length;
                connectionSendWindow -= length;
                streamSendWindow -= length;

                if (last)
                {
                    requestEnded = true;
                }
            }
        }

        private async Task TrySendGoAwayAsync(Http2ErrorCode errorCode)
        {
            try
            {
                writer.AppendGoAway(0, errorCode); // we never accept server initiated streams
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await writer.FlushAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best effort, the connection is about to be closed anyway
            }
        }

        #endregion

        #region Receiving

        private async ValueTask<Http2Frame> ReadFrameAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (readTimeout <= TimeSpan.Zero || readTimeout == Timeout.InfiniteTimeSpan)
                {
                    return await reader.ReadAsync(options.MaxFrameSize, cancellationToken).ConfigureAwait(false);
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(readTimeout);

                try
                {
                    return await reader.ReadAsync(options.MaxFrameSize, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"The server did not send any HTTP/2 data within {readTimeout}.");
                }
            }
            catch (EndOfStreamException ex)
            {
                throw new IOException("The server closed the connection before the HTTP/2 response was complete.", ex);
            }
        }

        private async Task HandleFrameAsync(Http2Frame frame, Http2Request request, CancellationToken cancellationToken)
        {
            switch (frame.Type)
            {
                case Http2FrameType.Data:
                    HandleData(frame, request);
                    break;

                case Http2FrameType.Headers:
                    await HandleHeadersAsync(frame, cancellationToken).ConfigureAwait(false);
                    break;

                case Http2FrameType.Priority:
                    break; // deprecated, nothing to do

                case Http2FrameType.RstStream:
                    HandleRstStream(frame);
                    break;

                case Http2FrameType.Settings:
                    HandleSettings(frame);
                    break;

                case Http2FrameType.PushPromise:
                    throw ConnectionError(Http2ErrorCode.ProtocolError, "Received PUSH_PROMISE although server push is disabled.");

                case Http2FrameType.Ping:
                    HandlePing(frame);
                    break;

                case Http2FrameType.GoAway:
                    HandleGoAway(frame);
                    break;

                case Http2FrameType.WindowUpdate:
                    HandleWindowUpdate(frame);
                    break;

                case Http2FrameType.Continuation:
                    throw ConnectionError(Http2ErrorCode.ProtocolError, "Received CONTINUATION without a preceding HEADERS frame.");

                default:
                    break; // unknown frame types must be ignored
            }
        }

        private void HandleData(Http2Frame frame, Http2Request request)
        {
            if (frame.StreamId != StreamId)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, $"Received DATA for stream {frame.StreamId}.");
            }

            if (!finalHeadersReceived)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, "Received DATA before the response headers.");
            }

            var payload = frame.Payload.AsSpan();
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

            if (request.ReadBody)
            {
                responseBody!.Write(data);
            }

            // Flow control counts the whole payload, padding included
            connectionReceiveUnacked += payload.Length;

            if (frame.Has(Http2FrameFlags.EndStream))
            {
                responseEnded = true;
            }
            else
            {
                streamReceiveUnacked += payload.Length;
            }

            AppendWindowUpdates();
        }

        // Gives consumed window back to the server, in batches
        private void AppendWindowUpdates()
        {
            if (connectionReceiveUnacked > 0 && connectionReceiveUnacked >= options.InitialConnectionWindowSize / 2)
            {
                writer.AppendWindowUpdate(0, connectionReceiveUnacked);
                connectionReceiveUnacked = 0;
            }

            if (!responseEnded && streamReceiveUnacked > 0 && streamReceiveUnacked >= options.InitialStreamWindowSize / 2)
            {
                writer.AppendWindowUpdate(StreamId, streamReceiveUnacked);
                streamReceiveUnacked = 0;
            }
        }

        private async Task HandleHeadersAsync(Http2Frame frame, CancellationToken cancellationToken)
        {
            if (frame.StreamId != StreamId)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, $"Received HEADERS for stream {frame.StreamId}.");
            }

            // Collect the header block, it can be split over CONTINUATION frames
            using var block = new MemoryStream();
            block.Write(GetHeaderBlockFragment(frame));

            bool endHeaders = frame.Has(Http2FrameFlags.EndHeaders);
            while (!endHeaders)
            {
                var continuation = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);

                if (continuation.Type != Http2FrameType.Continuation || continuation.StreamId != frame.StreamId)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError, "Expected CONTINUATION after HEADERS without END_HEADERS.");
                }

                block.Write(continuation.Payload);
                endHeaders = continuation.Has(Http2FrameFlags.EndHeaders);

                if (block.Length > (long)options.MaxHeaderListSize * 2)
                {
                    throw ConnectionError(Http2ErrorCode.EnhanceYourCalm, "The response header block is too large.");
                }
            }

            var fields = hpack.Decode(block.ToArray());
            ProcessHeaderFields(fields, frame.Has(Http2FrameFlags.EndStream));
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

        private void ProcessHeaderFields(List<KeyValuePair<string, string>> fields, bool endStream)
        {
            if (finalHeadersReceived)
            {
                // Trailers. They were decoded to keep HPACK in sync but are not exposed.
                if (!endStream)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError, "Trailing HEADERS without END_STREAM.");
                }

                responseEnded = true;
                return;
            }

            int? status = null;
            var headers = new List<KeyValuePair<string, string>>(fields.Count);

            foreach (var field in fields)
            {
                if (field.Key.StartsWith(':'))
                {
                    if (field.Key != ":status" || status != null)
                    {
                        throw ConnectionError(Http2ErrorCode.ProtocolError, $"Unexpected pseudo-header '{field.Key}' in the response.");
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
                throw ConnectionError(Http2ErrorCode.ProtocolError, $"Missing or invalid :status ({status?.ToString() ?? "none"}).");
            }

            if (status < 200)
            {
                // Informational response (100 Continue, 103 Early Hints): the final response follows
                if (endStream)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError, "Informational response with END_STREAM.");
                }

                return;
            }

            finalHeadersReceived = true;
            responseStatus = status.Value;
            responseHeaders = headers;
            responseBody = new MemoryStream();

            if (endStream)
            {
                responseEnded = true;
            }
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

            if (frame.StreamId == StreamId)
            {
                var code = (Http2ErrorCode)BinaryPrimitives.ReadUInt32BigEndian(frame.Payload);
                throw new Http2Exception(code, "The server reset the stream.", isConnectionError: false);
            }
        }

        private void HandleSettings(Http2Frame frame)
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

                return;
            }

            if (frame.Payload.Length % 6 != 0)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "SETTINGS length is not a multiple of 6.");
            }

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
                            throw ConnectionError(Http2ErrorCode.FlowControlError, "Invalid SETTINGS_INITIAL_WINDOW_SIZE.");
                        }

                        // A change applies to all open streams (and may make the window negative)
                        streamSendWindow += value - peerInitialWindowSize;
                        peerInitialWindowSize = (int)value;

                        if (streamSendWindow > int.MaxValue)
                        {
                            throw ConnectionError(Http2ErrorCode.FlowControlError, "Stream window overflow.");
                        }
                        break;

                    case Http2SettingId.MaxFrameSize:
                        if (value < 16384 || value > 16_777_215)
                        {
                            throw ConnectionError(Http2ErrorCode.ProtocolError, "Invalid SETTINGS_MAX_FRAME_SIZE.");
                        }

                        peerMaxFrameSize = (int)value;
                        break;

                    // HeaderTableSize: request headers use only the static table (see HPackCodec).
                    // MaxConcurrentStreams / MaxHeaderListSize: irrelevant for a single small request.
                    // Unknown settings must be ignored.
                    default:
                        break;
                }
            }

            writer.Append(Http2FrameType.Settings, Http2FrameFlags.Ack, 0, ReadOnlySpan<byte>.Empty);
        }

        private void HandlePing(Http2Frame frame)
        {
            if (frame.StreamId != 0)
            {
                throw ConnectionError(Http2ErrorCode.ProtocolError, "PING on a stream other than 0.");
            }

            if (frame.Payload.Length != 8)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "PING must be 8 bytes long.");
            }

            if (!frame.Has(Http2FrameFlags.Ack))
            {
                writer.Append(Http2FrameType.Ping, Http2FrameFlags.Ack, 0, frame.Payload);
            }
        }

        private void HandleGoAway(Http2Frame frame)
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

            if (lastStreamId < StreamId)
            {
                // The server did not (and will not) process our request
                throw new Http2Exception(code, "The server sent GOAWAY without processing the request.", isConnectionError: false);
            }

            // Otherwise the request is still being processed: keep reading until it completes.
            // If the server closes the connection before that, ReadFrameAsync reports it.
        }

        private void HandleWindowUpdate(Http2Frame frame)
        {
            if (frame.Payload.Length != 4)
            {
                throw ConnectionError(Http2ErrorCode.FrameSizeError, "WINDOW_UPDATE must be 4 bytes long.");
            }

            uint increment = BinaryPrimitives.ReadUInt32BigEndian(frame.Payload) & 0x7FFFFFFF;

            if (frame.StreamId == 0)
            {
                if (increment == 0)
                {
                    throw ConnectionError(Http2ErrorCode.ProtocolError, "WINDOW_UPDATE with an increment of 0.");
                }

                connectionSendWindow += increment;
                if (connectionSendWindow > int.MaxValue)
                {
                    throw ConnectionError(Http2ErrorCode.FlowControlError, "Connection window overflow.");
                }
            }
            else if (frame.StreamId == StreamId)
            {
                if (increment == 0)
                {
                    throw new Http2Exception(Http2ErrorCode.ProtocolError, "WINDOW_UPDATE with an increment of 0.", isConnectionError: false);
                }

                streamSendWindow += increment;
                if (streamSendWindow > int.MaxValue)
                {
                    throw new Http2Exception(Http2ErrorCode.FlowControlError, "Stream window overflow.", isConnectionError: false);
                }
            }
            // else: a stream we don't know (e.g. already closed): ignore
        }

        #endregion

        private static Http2Exception ConnectionError(Http2ErrorCode code, string message) => new(code, message, isConnectionError: true);
    }
}
