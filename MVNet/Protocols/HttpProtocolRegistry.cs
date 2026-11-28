using System.Net.Security;
using System.Text;

namespace MVNet.Protocols
{
    /// <summary>
    /// The set of HTTP protocol versions a <see cref="FetchClient"/> can speak.
    /// It decides which handlers are eligible for a request (<see cref="HttpRequest.Version"/> combined with
    /// <see cref="FetchClient.VersionPolicy"/>), which ALPN ids are offered during the TLS handshake,
    /// and which handler is used once the server has answered.
    /// </summary>
    public sealed class HttpProtocolRegistry
    {
        // Always sorted by version, highest first (= order of preference).
        private readonly List<IHttpProtocolHandler> handlers = new();

        /// <summary>
        /// The registered handlers, highest version first.
        /// </summary>
        public IReadOnlyList<IHttpProtocolHandler> Handlers => handlers;

        /// <summary>
        /// Registers a protocol handler. An existing handler for the same major version is replaced.
        /// </summary>
        public void Register(IHttpProtocolHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            handlers.RemoveAll(h => h.Version.Major == handler.Version.Major);
            handlers.Add(handler);
            handlers.Sort((a, b) => b.Version.CompareTo(a.Version));
        }

        /// <summary>
        /// Removes the handler of the given major version (e.g. 2 to disable HTTP/2).
        /// </summary>
        public bool Unregister(int majorVersion) => handlers.RemoveAll(h => h.Version.Major == majorVersion) > 0;

        /// <summary>
        /// Gets the handler of the given type, or null if it is not registered.
        /// </summary>
        public T? Get<T>() where T : class, IHttpProtocolHandler => handlers.OfType<T>().FirstOrDefault();

        /// <summary>
        /// Handlers eligible for a request, in order of preference.
        /// </summary>
        internal IReadOnlyList<IHttpProtocolHandler> GetCandidates(Version requested, HttpVersionPolicy policy)
        {
            var candidates = handlers.Where(h => policy switch
            {
                HttpVersionPolicy.RequestVersionExact => h.Version.Major == requested.Major,
                HttpVersionPolicy.RequestVersionOrHigher => h.Version.Major >= requested.Major,
                _ => h.Version.Major <= requested.Major
            }).ToList();

            if (candidates.Count == 0)
            {
                throw new NotSupportedException($"No protocol handler is registered for HTTP/{requested} ({policy}).");
            }

            return candidates;
        }

        /// <summary>
        /// The ALPN ids to offer in the TLS handshake, or null if none should be offered.
        /// </summary>
        internal List<SslApplicationProtocol>? GetAlpnProtocols(IReadOnlyList<IHttpProtocolHandler> candidates)
        {
            // When HTTP/1.x is the only option, don't send the ALPN extension at all. This keeps the
            // TLS ClientHello of plain HTTP/1.1 requests identical to what previous versions sent.
            if (candidates.All(h => h.Version.Major == 1))
            {
                return null;
            }

            var protocols = candidates
                .Where(h => h.AlpnId != null)
                .Select(h => new SslApplicationProtocol(h.AlpnId!))
                .ToList();

            return protocols.Count == 0 ? null : protocols;
        }

        /// <summary>
        /// Picks the handler to use once the connection is established.
        /// </summary>
        internal IHttpProtocolHandler Select(IReadOnlyList<IHttpProtocolHandler> candidates, Version requested,
            bool isTls, SslApplicationProtocol negotiated)
        {
            if (isTls)
            {
                if (!negotiated.Protocol.IsEmpty)
                {
                    var match = candidates.FirstOrDefault(h => h.AlpnId != null && negotiated.Equals(new SslApplicationProtocol(h.AlpnId)));
                    return match ?? throw new NotSupportedException(
                        $"The server selected the protocol '{Encoding.UTF8.GetString(negotiated.Protocol.Span)}' (ALPN), which is not allowed for this request.");
                }

                // The server did not select anything through ALPN, so HTTP/1.x is the only thing we can assume.
                return candidates.FirstOrDefault(h => h.Version.Major == 1)
                    ?? throw new NotSupportedException(
                        $"The server does not support ALPN (HTTP/1.1 only), but HTTP/{requested} was required.");
            }

            // No TLS means no negotiation: use the eligible handler that is closest to the requested version.
            // For HTTP/2 this means "prior knowledge" (h2c).
            return candidates
                .Where(h => h.SupportsCleartext)
                .OrderBy(h => Math.Abs(h.Version.Major - requested.Major))
                .ThenByDescending(h => h.Version)
                .FirstOrDefault()
                ?? throw new NotSupportedException($"HTTP/{requested} cannot be used without TLS.");
        }
    }
}
