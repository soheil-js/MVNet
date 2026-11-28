using System.Net;
using System.Text;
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
    /// </summary>
    internal class HttpResponseBuilder
    {
        private static readonly byte[] CRLF = Encoding.UTF8.GetBytes("\r\n");

        private TransportReadBuffer reader = null!;
        private HttpResponse response = null!;
        private readonly Dictionary<string, List<string>> contentHeaders = new(StringComparer.OrdinalIgnoreCase);
        private int contentLength = -1;
        private bool bodyComplete;
        private bool responseWantsClose;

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
            contentHeaders.Clear();
            contentLength = -1;
            bodyComplete = false;
            responseWantsClose = false;
            IsConnectionReusable = false;

            response = new HttpResponse
            {
                Request = request
            };

            try
            {
                await ReceiveFirstLineAsync(cancellationToken).ConfigureAwait(false);
                await ReceiveHeadersAsync(cancellationToken).ConfigureAwait(false);

                if (IsHeadRequest(request.Method))
                {
                    bodyComplete = true;
                }
                else
                {
                    await ReceiveContentAsync(readResponseContent, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                response.Dispose();
                throw;
            }

            IsConnectionReusable = ComputeIsConnectionReusable();
            return response;
        }

        private static bool IsHeadRequest(HttpMethod method)
            => string.Equals(method.Method, "HEAD", StringComparison.OrdinalIgnoreCase);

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

        private async Task ReceiveContentAsync(bool readResponseContent, CancellationToken cancellationToken)
        {
            // A response without any content header carries no body that the caller could use.
            if (contentHeaders.Count == 0)
            {
                response.Content = new ByteArrayContent(Array.Empty<byte>());
                bodyComplete = true;
                return;
            }

            contentLength = GetContentLength();

            if (!readResponseContent)
            {
                response.Content = new ByteArrayContent(Array.Empty<byte>());
                return; // the body is still on the wire, so the connection cannot be reused
            }

            Stream body;
            bool complete;

            if (response.Headers.ContainsKey("Transfer-Encoding"))
            {
                (body, complete) = await ReadChunkedBodyAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (contentLength > -1)
            {
                (body, complete) = await ReadContentLengthBodyAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (body, complete) = await ReadBodyUntilCloseAsync(cancellationToken).ConfigureAwait(false);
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
                response.Content.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }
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
            var body = new MemoryStream(contentLength == -1 ? 0 : contentLength);
            int remaining = contentLength;

            while (remaining > 0)
            {
                if (reader.Available == 0 && !await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
                {
                    return (body, false); // the connection ended before the body was complete
                }

                int take = Math.Min(remaining, reader.Available);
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
                        return (decoder.DecodedStream, false);
                    }

                    int before = reader.Available;
                    var sequence = new System.Buffers.ReadOnlySequence<byte>(reader.Memory);
                    decoder.Decode(ref sequence);
                    reader.Advance(before - (int)sequence.Length);

                    if (!decoder.Finished && reader.Available == before)
                    {
                        // The decoder needs more data to make progress.
                        if (!await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
                        {
                            return (decoder.DecodedStream, false);
                        }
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

            while (await reader.ReadMoreAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.Available == 0)
                {
                    continue;
                }

                body.Write(reader.Memory.Span);
                reader.Advance(reader.Available);
            }

            // The end of a "read until close" body is the end of the connection, so it can never be reused.
            return (body, false);
        }

        private bool ComputeIsConnectionReusable()
        {
            if (responseWantsClose || !bodyComplete || reader.Available != 0)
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

        private int GetContentLength()
        {
            if (contentHeaders.TryGetValue("Content-Length", out var values))
            {
                if (int.TryParse(values[0], out var length))
                {
                    return length;
                }
            }

            return -1;
        }
    }
}
