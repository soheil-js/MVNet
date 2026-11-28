namespace MVNet.Protocols
{
    /// <summary>
    /// Implements one version of the HTTP protocol (HTTP/1.1, HTTP/2, ...).
    /// <para>
    /// This is the extension point for new protocol versions: implement this interface and register
    /// the handler with <see cref="FetchClient.Protocols"/>. <see cref="FetchClient"/> takes care of
    /// connecting, TLS and ALPN negotiation, and then hands the established <see cref="HttpConnection"/>
    /// to the handler that was selected.
    /// </para>
    /// </summary>
    public interface IHttpProtocolHandler
    {
        /// <summary>
        /// A display name, e.g. "HTTP/2".
        /// </summary>
        string Name { get; }

        /// <summary>
        /// The protocol version implemented by this handler (1.1, 2.0, 3.0, ...).
        /// It is matched against <see cref="HttpRequest.Version"/> and <see cref="FetchClient.VersionPolicy"/>.
        /// Only one handler per major version can be registered.
        /// </summary>
        Version Version { get; }

        /// <summary>
        /// The ALPN protocol id advertised during the TLS handshake (e.g. "http/1.1", "h2"),
        /// or null if the protocol is not negotiated through ALPN on a TCP+TLS connection
        /// (this is the case for HTTP/3, which runs on QUIC).
        /// </summary>
        string? AlpnId { get; }

        /// <summary>
        /// Whether the protocol can be used on a plain-text connection (no TLS).
        /// HTTP/1.1 can; HTTP/2 can only be used with "prior knowledge" (h2c), i.e. when explicitly requested.
        /// </summary>
        bool SupportsCleartext { get; }

        /// <summary>
        /// Sends <paramref name="request"/> over the already established <paramref name="connection"/>
        /// and returns the response.
        /// </summary>
        Task<HttpResponse> SendAsync(HttpRequest request, HttpConnection connection, HttpSendOptions options,
            CancellationToken cancellationToken);
    }
}
