namespace MVNet.Protocols.Http1
{
    /// <summary>
    /// HTTP/1.0 and HTTP/1.1 (text based, one request per connection).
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
            var buffer = await request.GetBytesAsync(cancellationToken).ConfigureAwait(false);
            await connection.Stream.WriteAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);

            options.RawRequests?.Add(buffer);

            return await new HttpResponseBuilder()
                .GetResponseAsync(request, connection.Stream, options.ReadResponseContent, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
