using System.Net;

namespace MVNet.Protocols.Http2
{
    /// <summary>
    /// HTTP/2 (RFC 9113) with HPACK header compression (RFC 7541, provided by the hpack library).
    /// Negotiated through ALPN ("h2") on TLS connections, or used with prior knowledge (h2c) on plain-text ones.
    /// </summary>
    public sealed class Http2ProtocolHandler : IHttpProtocolHandler
    {
        // Headers that are specific to an HTTP/1.x connection and must not be sent over HTTP/2 (RFC 9113, 8.2.2)
        private static readonly HashSet<string> connectionSpecificHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade"
        };

        // Header values that should never end up in a compression table (RFC 7541, 7.1.3)
        private static readonly HashSet<string> sensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Authorization", "Proxy-Authorization", "Cookie"
        };

        /// <summary>
        /// The settings used by this handler.
        /// </summary>
        public Http2Options Options { get; }

        /// <inheritdoc/>
        public string Name => "HTTP/2";

        /// <inheritdoc/>
        public Version Version { get; } = new(2, 0);

        /// <inheritdoc/>
        public string? AlpnId => "h2";

        /// <inheritdoc/>
        public bool SupportsCleartext => true;

        public Http2ProtocolHandler(Http2Options? options = null)
        {
            Options = options ?? new Http2Options();
        }

        /// <inheritdoc/>
        public async Task<HttpResponse> SendAsync(HttpRequest request, HttpConnection connection,
            HttpSendOptions options, CancellationToken cancellationToken)
        {
            var body = await request.GetBodyBytesAsync(cancellationToken).ConfigureAwait(false);

            var h2Request = new Http2Request
            {
                Headers = BuildHeaders(request, body),
                Body = body,
                ReadBody = options.ReadResponseContent,
                RawSink = options.RawRequests == null ? null : options.RawRequests.Add,
                InactivityTimeout = options.ReadWriteTimeout
            };

            var h2Connection = connection.MultiplexedConnection;
            bool ownsConnection = false;

            if (h2Connection == null)
            {
                // The handler was used directly, without the connection pool: give this connection its own
                // multiplexed state, which is closed when the request is done.
                h2Connection = new Http2Connection(connection.Transport, Options);
                await h2Connection.StartAsync(cancellationToken).ConfigureAwait(false);
                ownsConnection = true;
            }

            try
            {
                // The stream is independent from the streams of other requests on the same connection.
                var h2Response = await h2Connection.SendAsync(h2Request, cancellationToken).ConfigureAwait(false);

                return await BuildResponseAsync(request, h2Response, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (ownsConnection)
                {
                    h2Connection.Dispose();
                }
            }
        }

        private List<Http2HeaderField> BuildHeaders(HttpRequest request, byte[]? body)
        {
            var regularHeaders = request.CollectHeaders(addConnectionClose: false);
            var uri = request.Uri;

            // A Host header set by the user (e.g. to reach a virtual host) becomes the :authority
            var authority = regularHeaders
                .Where(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                .Select(h => h.Value)
                .FirstOrDefault() ?? uri.Authority;

            var pseudoHeaders = new Dictionary<string, string>
            {
                [":method"] = request.Method.Method,
                [":authority"] = authority,
                [":scheme"] = uri.Scheme,
                [":path"] = uri.PathAndQuery
            };

            var headers = new List<Http2HeaderField>(regularHeaders.Count + 4);
            foreach (var name in Options.PseudoHeaderOrder)
            {
                headers.Add(new Http2HeaderField(name, pseudoHeaders[name]));
            }

            bool hasContentLength = false;
            foreach (var header in regularHeaders)
            {
                if (connectionSpecificHeaders.Contains(header.Key))
                {
                    continue;
                }

                // TE is only allowed with the value "trailers"
                if (header.Key.Equals("TE", StringComparison.OrdinalIgnoreCase) &&
                    !header.Value.Trim().Equals("trailers", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    hasContentLength = true;
                }

                // HTTP/2 header names must be lower case
                headers.Add(new Http2HeaderField(header.Key.ToLowerInvariant(), header.Value, sensitiveHeaders.Contains(header.Key)));
            }

            if (body is { Length: > 0 } && !hasContentLength)
            {
                headers.Add(new Http2HeaderField("content-length", body.Length.ToString()));
            }

            return headers;
        }

        private static async Task<HttpResponse> BuildResponseAsync(HttpRequest request, Http2Response h2Response,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponse
            {
                Request = request,
                Version = new Version(2, 0),
                StatusCode = (HttpStatusCode)h2Response.Status
            };

            var contentHeaders = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var header in h2Response.Headers)
            {
                if (header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Set-Cookie2", StringComparison.OrdinalIgnoreCase))
                {
                    if (header.Value.Length > 0)
                    {
                        request.Cookies.Set(request.Uri, header.Value);
                    }
                }
                else if (ContentHelper.IsContentHeader(header.Key))
                {
                    if (!contentHeaders.TryGetValue(header.Key, out var values))
                    {
                        contentHeaders[header.Key] = values = new List<string>();
                    }

                    values.Add(header.Value);
                }
                else
                {
                    response.Headers[header.Key] = header.Value;
                }
            }

            if (h2Response.Body != null)
            {
                Stream body = h2Response.Body;

                if (contentHeaders.TryGetValue("Content-Encoding", out var encodings))
                {
                    // Same behavior as HTTP/1.1: decompress the body, the headers stay untouched
                    var decoded = ContentDecoder.Decompress(body, encodings[0]);
                    if (!ReferenceEquals(decoded, body))
                    {
                        using (decoded)
                        {
                            var decompressed = new MemoryStream();
                            await decoded.CopyToAsync(decompressed, cancellationToken).ConfigureAwait(false);
                            body = decompressed;
                        }
                    }
                }

                body.Seek(0, SeekOrigin.Begin);
                response.Content = new StreamContent(body);
            }
            else
            {
                response.Content = new ByteArrayContent(Array.Empty<byte>());
            }

            foreach (var pair in contentHeaders)
            {
                response.Content.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
            }

            return response;
        }
    }
}
