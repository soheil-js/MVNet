using MVNet.Transport;

namespace MVNet.Protocols.Http1
{
    /// <summary>
    /// HTTP/1.0 and HTTP/1.1 (text based, one request at a time per connection).
    /// <para>
    /// HTTP/1.1 has no multiplexing, so a connection carries exactly one request/response exchange at a time.
    /// The handler takes the exclusive lease of the transport for the whole exchange: the request is written, the
    /// response is read, and only then is the connection released. Exclusive ownership between requests is
    /// guaranteed by <see cref="HttpConnectionPool"/>, which hands a connection to one request at a time and uses
    /// several connections for concurrent requests.
    /// </para>
    /// </summary>
    public sealed class Http1ProtocolHandler : IHttpProtocolHandler
    {
        /// <inheritdoc/>
        public string Name => "HTTP/1.1";

        /// <inheritdoc/>
        public Version Version { get; } = new(1, 1);

        /// <inheritdoc/>
        public string? AlpnId => "http/1.1";

        /// <inheritdoc/>
        public bool SupportsCleartext => true;

        /// <inheritdoc/>
        public async Task<HttpResponse> SendAsync(HttpRequest request, HttpConnection connection,
            HttpSendOptions options, CancellationToken cancellationToken)
        {
            // Nothing may be reused from an earlier (possibly failed) exchange.
            connection.IsReusable = false;

            using var lease = await connection.Transport.AcquireExclusiveAsync(cancellationToken).ConfigureAwait(false);

            // ReadWriteTimeout is an inactivity timeout, not a deadline for the whole exchange: it bounds how long a
            // single read or write may wait for the peer to make progress, and every successful operation starts a
            // new wait. The response therefore takes as long as the server needs, as long as it keeps sending.
            var inactivityTimeout = options.ReadWriteTimeout;

            var buffer = await request.GetBytesAsync(cancellationToken).ConfigureAwait(false);
            await lease.WriteAsync(buffer, inactivityTimeout, cancellationToken).ConfigureAwait(false);
            await lease.FlushAsync(inactivityTimeout, cancellationToken).ConfigureAwait(false);

            options.RawRequests?.Add(buffer);

            var reader = new TransportReadBuffer(lease, readTimeout: inactivityTimeout);
            var builder = new HttpResponseBuilder();
            var response = await builder
                .GetResponseAsync(request, reader, options.ReadResponseContent, cancellationToken)
                .ConfigureAwait(false);

            // The connection may only go back to the pool when the request did not ask for it to be closed and the
            // response was complete and framed exactly (see HttpResponseBuilder).
            connection.IsReusable = builder.IsConnectionReusable && request.RequestsKeepAlive();

            return response;
        }
    }
}
