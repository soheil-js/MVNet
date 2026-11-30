using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using MVNet.Protocols.Http1;
using MVNet.Transport;

namespace MVNet
{
    /// <summary>
    /// Parses an HTTP/1.x response from a <see cref="TransportReadBuffer"/>.
    /// <para>
    /// The parser consumes exactly the bytes that belong to the response, which lets the caller know whether the
    /// connection can carry another request afterwards: the response must be complete, framed exactly and the
    /// buffer must be empty.
    /// </para>
    /// <para>
    /// Body framing follows RFC 9112 section 6.3 and is decided only by the framing headers, never by the presence
    /// of content metadata: HEAD, 1xx, 204, 304 and a successful CONNECT have no body, everything else is framed by
    /// <c>Transfer-Encoding: chunked</c>, then by <c>Content-Length</c>, and only then by the end of the connection.
    /// </para>
    /// </summary>
    internal class HttpResponseBuilder
    {
        /// <summary>
        /// The number of interim (1xx) responses that are tolerated before the final response.
        /// </summary>
        private const int MaxInterimResponses = 32;

        private static readonly byte[] CRLF = Encoding.UTF8.GetBytes("\r\n");

        private TransportReadBuffer reader = null!;
        private HttpResponse response = null!;
        private readonly Dictionary<string, List<string>> contentHeaders = new(StringComparer.OrdinalIgnoreCase);
        private long contentLength = -1;
        private bool bodyComplete;
        private bool responseWantsClose;
        private bool protocolSwitch;

        /// <summary>
        /// True when the complete response was read and the connection can be used for another exchange.
        /// </summary>
        internal bool IsConnectionReusable { get; private set; }

        /// <summary>
        /// Builds an <see cref="HttpResponse"/> by reading from <paramref name="reader"/>.
        /// </summary>
        internal async Task<HttpResponse> GetResponseAsync(HttpRequest request, TransportReadBuffer reader,
            bool readResponseContent = true, CancellationToken cancellationToken = default)
        {
            this.reader = reader;
            ResetMessageState();

            response = new HttpResponse
            {
                Request = request
            };

            try
            {
                await ReceiveResponseHeadAsync(cancellationToken).ConfigureAwait(false);
                await ReceiveContentAsync(request, readResponseContent, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            IsConnectionReusable = ComputeIsConnectionReusable();
            return response;
        }

        private void ResetMessageState()
        {
            contentHeaders.Clear();
            contentLength = -1;
            bodyComplete = false;
            responseWantsClose = false;
            protocolSwitch = false;
            IsConnectionReusable = false;
        }

        /// <summary>
        /// Reads the status line and the header block, skipping every interim (1xx) response, until the response that
        /// actually answers the request was received.
        /// </summary>
        private async Task ReceiveResponseHeadAsync(CancellationToken cancellationToken)
        {
            for (int interim = 0; ; interim++)
            {
                await ReceiveFirstLineAsync(cancellationToken).ConfigureAwait(false);
                await ReceiveHeadersAsync(cancellationToken).ConfigureAwait(false);

                if (!IsInterimResponse(response.StatusCode))
                {
                    return;
                }

                if (interim >= MaxInterimResponses)
                {
                    throw new Http1ProtocolException(
                        $"The server sent more than {MaxInterimResponses} interim responses to a single request.");
                }

                // A 1xx response is not the answer of the request (RFC 9110 section 15.2): whatever it announced is
                // discarded and the next message on the connection is the one that counts. This is what makes
                // "100 Continue" and "103 Early Hints" transparent to the caller.
                response.Headers.Clear();
                contentHeaders.Clear();
                responseWantsClose = false;
            }
        }

        /// <summary>
        /// 1xx responses are interim, except 101: that one tells the client to stop speaking HTTP on the connection,
        /// so it is the final message of the HTTP exchange and never an interim one.
        /// </summary>
        private static bool IsInterimResponse(HttpStatusCode status)
        {
            int code = (int)status;

            return code >= 100 && code < 200 && code != 101;
        }

        private static bool IsHeadRequest(HttpMethod method)
            => string.Equals(method.Method, "HEAD", StringComparison.OrdinalIgnoreCase);

        private static bool IsConnectRequest(HttpMethod method)
            => string.Equals(method.Method, "CONNECT", StringComparison.OrdinalIgnoreCase);

        // Parses the first line, for example
        // HTTP/1.1 200 OK
        private async Task ReceiveFirstLineAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                var buffered = reader.Memory;
                int crlfIndex = buffered.Span.IndexOf(CRLF);

                if (crlfIndex >= 0)
                {
                    var startingLine = Encoding.UTF8.GetString(buffered.Span.Slice(0, crlfIndex));
                    reader.Advance(crlfIndex + 2);
                    ParseStatusLine(startingLine);
                    return;
                }

                if (!await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new IOException("The server closed the connection before sending a complete response.");
                }
            }
        }

        private void ParseStatusLine(string startingLine)
        {
            try
            {
                var fields = startingLine.Split(' ', 3);

                response.Version = Version.Parse(fields[0].Trim()[5..]);
                response.StatusCode = (HttpStatusCode)int.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or IndexOutOfRangeException or OverflowException
                or ArgumentException)
            {
                throw new FormatException($"Invalid first line of the HTTP response: {startingLine}", ex);
            }
        }

        // Parses the headers
        private async Task ReceiveHeadersAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                var buffered = reader.Memory;
                int crlfIndex = buffered.Span.IndexOf(CRLF);

                if (crlfIndex < 0)
                {
                    if (!await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw new IOException("The server closed the connection before the response headers were complete.");
                    }

                    continue;
                }

                var line = buffered.Span.Slice(0, crlfIndex);
                reader.Advance(crlfIndex + 2);

                if (line.Length == 0)
                {
                    return; // the empty line ends the header block
                }

                ProcessHeaderLine(line);
            }
        }

        private void ProcessHeaderLine(ReadOnlySpan<byte> header)
        {
            if (header.Length == 0)
            {
                return;
            }

            var separatorPos = header.IndexOf((byte)':');

            // If not found, don't do anything because the header is not valid
            if (separatorPos == -1)
            {
                return;
            }

            var headerName = Encoding.UTF8.GetString(header.Slice(0, separatorPos));
            var headerValuespan = header.Slice(separatorPos + 1); // skip ':'
            var headerValue = headerValuespan[0] == (byte)' ' ? Encoding.UTF8.GetString(headerValuespan.Slice(1)) : Encoding.UTF8.GetString(headerValuespan); // trim the white space

            // If the header is Set-Cookie, add the cookie
            if (headerName.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ||
                headerName.Equals("Set-Cookie2", StringComparison.OrdinalIgnoreCase))
            {
                SetCookie(response, headerValue);
            }
            else if (headerName.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                     headerValue.Contains("close", StringComparison.OrdinalIgnoreCase))
            {
                responseWantsClose = true;
                response.Headers[headerName] = headerValue;
            }
            // If it's a content header
            else if (ContentHelper.IsContentHeader(headerName))
            {
                if (contentHeaders.TryGetValue(headerName, out var values))
                {
                    values.Add(headerValue);
                }
                else
                {
                    values = new List<string>
                    {
                        headerValue
                    };

                    contentHeaders.Add(headerName, values);
                }
            }
            else
            {
                response.Headers[headerName] = headerValue;
            }
        }

        // Sets the value of a cookie
        private static void SetCookie(HttpResponse response, string value)
        {
            if (value.Length == 0)
            {
                return;
            }

            response.Request.Cookies.Set(response.Request.Uri, value);
        }

        private async Task ReceiveContentAsync(HttpRequest request, bool readResponseContent,
            CancellationToken cancellationToken)
        {
            int status = (int)response.StatusCode;
            bool successfulConnect = IsConnectRequest(request.Method) && status >= 200 && status < 300;

            // 101 and a successful CONNECT both end the HTTP conversation on this connection: from here on the bytes
            // belong to another protocol, so the connection can never be pooled as an HTTP connection.
            if (status == 101 || successfulConnect)
            {
                protocolSwitch = true;
            }

            // No body, whatever the framing headers claim (RFC 9112 section 6.3): HEAD answers the request without
            // one, 1xx/204/304 never have one, and a successful CONNECT turns the connection into a tunnel.
            if (IsHeadRequest(request.Method) || status < 200 || status == 204 || status == 304 || successfulConnect)
            {
                response.Content = new ByteArrayContent(Array.Empty<byte>());
                bodyComplete = true;
                return;
            }

            if (!readResponseContent)
            {
                response.Content = new ByteArrayContent(Array.Empty<byte>());
                return; // the body is still on the wire, so the connection cannot be reused
            }

            Stream body;
            bool complete;
            bool chunked = HasChunkedTransferEncoding();

            if (chunked)
            {
                (body, complete) = await ReadChunkedBodyAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                contentLength = GetContentLength();

                (body, complete) = contentLength >= 0
                    ? await ReadContentLengthBodyAsync(cancellationToken).ConfigureAwait(false)
                    : await ReadBodyUntilCloseAsync(cancellationToken).ConfigureAwait(false);
            }

            bodyComplete = complete;

            if (contentHeaders.TryGetValue("Content-Encoding", out var encodings) && encodings.Count > 0)
            {
                body = await DecompressAsync(body, encodings[0], cancellationToken).ConfigureAwait(false);
            }

            // Rewind the stream and set the content of the response and its headers
            body.Seek(0, SeekOrigin.Begin);
            response.Content = new StreamContent(body);

            foreach (var pair in contentHeaders)
            {
                // A Content-Length next to Transfer-Encoding contradicts the framing that was actually used, so it
                // is not exposed as the length of the content the caller received.
                if (chunked && pair.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                response.Content.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
        }

        /// <summary>
        /// True when the last coding of <c>Transfer-Encoding</c> is <c>chunked</c>, which is the only coding that
        /// defines the framing of the message.
        /// </summary>
        private bool HasChunkedTransferEncoding()
        {
            if (!response.Headers.TryGetValue("Transfer-Encoding", out var value) || value.Length == 0)
            {
                return false;
            }

            var codings = value.Split(',');

            for (int i = codings.Length - 1; i >= 0; i--)
            {
                var coding = codings[i].Trim();

                if (coding.Length == 0)
                {
                    continue;
                }

                return coding.Equals("chunked", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        /// <summary>
        /// Returns the announced body length, or -1 when the message has no <c>Content-Length</c>. A value that is
        /// not a non negative number, or conflicting values, are a protocol error instead of a silent fallback to
        /// "read until the connection closes", which would consume the next response.
        /// </summary>
        private long GetContentLength()
        {
            if (!contentHeaders.TryGetValue("Content-Length", out var values) || values.Count == 0)
            {
                return -1;
            }

            long length = -1;

            foreach (var value in values)
            {
                if (!long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                {
                    throw new Http1ProtocolException($"Invalid Content-Length header value: '{value}'.");
                }

                if (length >= 0 && length != parsed)
                {
                    throw new Http1ProtocolException("The response has conflicting Content-Length header values.");
                }

                length = parsed;
            }

            return length;
        }

        private static async Task<Stream> DecompressAsync(Stream body, string contentEncoding,
            CancellationToken cancellationToken)
        {
            var decoded = ContentDecoder.Decompress(body, contentEncoding);

            if (ReferenceEquals(decoded, body))
            {
                return body;
            }

            var decompressed = new MemoryStream();

            try
            {
                await decoded.CopyToAsync(decompressed, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await decoded.DisposeAsync().ConfigureAwait(false);
            }

            return decompressed;
        }

        private async Task<(Stream Body, bool Complete)> ReadContentLengthBodyAsync(CancellationToken cancellationToken)
        {
            var body = new MemoryStream((int)Math.Min(contentLength, 64 * 1024));
            long remaining = contentLength;

            while (remaining > 0)
            {
                if (reader.Available == 0 && !await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
                {
                    // A body that ends before its announced length is malformed, and the connection is gone anyway:
                    // reporting success here would hand the caller a silently truncated body.
                    throw new Http1ProtocolException(
                        $"The connection was closed after {contentLength - remaining} of the {contentLength} " +
                        "announced body bytes.");
                }

                int take = (int)Math.Min(remaining, reader.Available);
                body.Write(reader.Memory.Span.Slice(0, take));
                reader.Advance(take);
                remaining -= take;
            }

            return (body, true);
        }

        private async Task<(Stream Body, bool Complete)> ReadChunkedBodyAsync(CancellationToken cancellationToken)
        {
            var decoder = new ChunkedDecoderOptimized();

            try
            {
                while (!decoder.Finished)
                {
                    if (reader.Available == 0 && !await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw new Http1ProtocolException(
                            "The connection was closed before the chunked body was complete.");
                    }

                    int before = reader.Available;
                    var sequence = new ReadOnlySequence<byte>(reader.Memory);

                    decoder.Decode(ref sequence);

                    reader.Advance(before - (int)sequence.Length);

                    if (decoder.Finished)
                    {
                        break;
                    }

                    if (reader.Available == before &&
                        !await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw new Http1ProtocolException(
                            "The connection was closed before the chunked body was complete.");
                    }
                }

                return (decoder.DecodedStream, true);
            }
            catch
            {
                decoder.Dispose();
                throw;
            }
        }

        private async Task<(Stream Body, bool Complete)> ReadBodyUntilCloseAsync(CancellationToken cancellationToken)
        {
            var body = new MemoryStream();

            // The first part of the body usually arrived together with the header block, so it is already buffered
            // and has to be taken before reading more: a server that sends the whole response in one segment and
            // then closes the connection never makes ReadMoreAsync return true.
            do
            {
                if (reader.Available == 0)
                {
                    continue;
                }

                body.Write(reader.Memory.Span);
                reader.Advance(reader.Available);
            }
            while (await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false));

            // The end of a "read until close" body is the end of the connection, so it can never be reused.
            return (body, false);
        }

        private bool ComputeIsConnectionReusable()
        {
            // Any unconsumed byte means the connection is no longer aligned with a message boundary: the response
            // framing was wrong, or the peer sent something this client does not understand. Either way the
            // connection must not carry another request.
            if (responseWantsClose || protocolSwitch || !bodyComplete || reader.Available != 0)
            {
                return false;
            }

            if (response.Version.Major > 1)
            {
                return true;
            }

            if (response.Version >= new Version(1, 1))
            {
                return true;
            }

            // HTTP/1.0 keeps the connection open only when the server explicitly asked for it.
            return response.Headers.TryGetValue("Connection", out var connectionHeader) &&
                   connectionHeader.Contains("keep-alive", StringComparison.OrdinalIgnoreCase);
        }
    }
}
