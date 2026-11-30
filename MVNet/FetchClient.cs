using MVNet.Helpers;
using MVNet.Protocols;
using MVNet.Protocols.Http1;
using MVNet.Protocols.Http2;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;

namespace MVNet
{
    /// <summary>
    /// Sends HTTP requests and receives responses.
    /// <para>
    /// One instance can be shared by any number of concurrent requests: every request leases its own connection
    /// (or its own stream, for multiplexed protocols) from <see cref="ConnectionPool"/>, so no request can dispose,
    /// replace or read from the connection of another one.
    /// </para>
    /// </summary>
    public class FetchClient : IDisposable
    {
        private readonly SynchronizedCollection<byte[]> rawRequests;

        #region Properties

        /// <summary>
        /// The underlying proxy client.
        /// </summary>
        public ProxyClient Proxy { get; set; }

        /// <summary>
        /// The protocol versions this client can speak (HTTP/1.1 and HTTP/2 by default).
        /// Register an <see cref="IHttpProtocolHandler"/> here to add support for another version.
        /// </summary>
        public HttpProtocolRegistry Protocols { get; }

        /// <summary>
        /// The connections of this client. HTTP/1.1 connections are leased exclusively and reused when healthy,
        /// HTTP/2 connections are shared by all concurrent requests of an origin.
        /// </summary>
        public HttpConnectionPool ConnectionPool { get; }

        /// <summary>
        /// How <see cref="HttpRequest.Version"/> is interpreted. The default is
        /// <see cref="HttpVersionPolicy.RequestVersionOrLower"/>: the client uses the requested version
        /// if the server supports it and otherwise falls back to a lower one.
        /// <para>
        /// A request with the default version (1.1) always uses HTTP/1.1. Set <see cref="HttpRequest.Version"/>
        /// to <see cref="HttpVersion.Version20"/> to use HTTP/2 when the server supports it (over TLS, the
        /// protocol is negotiated with ALPN; without TLS, HTTP/2 is used with prior knowledge).
        /// </para>
        /// <para>
        /// Note: if <see cref="UseCustomCipherSuites"/> is enabled, HTTP/2 requires cipher suites that are
        /// allowed by RFC 9113 appendix A, otherwise servers refuse the connection.
        /// </para>
        /// </summary>
        public HttpVersionPolicy VersionPolicy { get; set; } = HttpVersionPolicy.RequestVersionOrLower;

        /// <summary>
        /// The settings of the HTTP/2 implementation.
        /// </summary>
        public Http2Options Http2Options { get; } = new();

        /// <summary>
        /// Gets the raw bytes of all the requests that were sent.
        /// For HTTP/2 these are the binary frames that were written (connection preface, settings, headers, data).
        /// </summary>
        public List<byte[]> RawRequests { get; } = new();

        /// <summary>
        /// Allow automatic redirection on 3xx reply.
        /// </summary>
        public bool AllowAutoRedirect { get; set; } = true;

        /// <summary>
        /// The maximum number of times a request will be redirected.
        /// </summary>
        public int MaxNumberOfRedirects { get; set; } = 8;

        /// <summary>
        /// Whether to read the content of the response. Set to false if you're only interested
        /// in headers.
        /// </summary>
        public bool ReadResponseContent { get; set; } = true;

        /// <summary>
        /// The allowed SSL or TLS protocols.
        /// </summary>
        public SslProtocols SslProtocols { get; set; } = SslProtocols.None;

        /// <summary>
        /// If true, <see cref="AllowedCipherSuites"/> will be used instead of the default ones.
        /// </summary>
        public bool UseCustomCipherSuites { get; set; } = false;

        /// <summary>
        /// The cipher suites to send to the server during the TLS handshake, in order.
        /// The default value of this property contains the cipher suites sent by Firefox as of 21 Dec 2020.
        /// </summary>
        public TlsCipherSuite[] AllowedCipherSuites { get; set; } = new TlsCipherSuite[]
        {
            TlsCipherSuite.TLS_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
            TlsCipherSuite.TLS_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA,
            TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA,
            TlsCipherSuite.TLS_RSA_WITH_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_RSA_WITH_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_RSA_WITH_AES_128_CBC_SHA,
            TlsCipherSuite.TLS_RSA_WITH_AES_256_CBC_SHA,
            TlsCipherSuite.TLS_RSA_WITH_3DES_EDE_CBC_SHA
        };

        /// <summary>
        /// Gets the type of decompression method used by the handler for automatic 
        /// decompression of the HTTP content response.
        /// </summary>
        /// <remarks>
        /// Support GZip and Deflate encoding automatically
        /// </remarks>
        public DecompressionMethods AutomaticDecompression => DecompressionMethods.GZip | DecompressionMethods.Deflate;

        /// <summary>
        /// Gets or sets the delegate that verifies the TLS certificate of the server.
        /// <para>
        /// The default is <c>null</c>, which leaves the validation to <see cref="SslStream"/>, so the normal platform
        /// rules apply: the chain has to lead to a trusted root, the certificate has to be valid right now, and its
        /// subject alternative names have to match the host of the request. A certificate that fails those rules
        /// makes the request fail with a <see cref="ProxyException"/> whose inner exception is the
        /// <see cref="AuthenticationException"/> reported by the TLS stack.
        /// </para>
        /// <para>
        /// Setting this callback <b>replaces</b> the platform validation: from then on the return value of the
        /// delegate is the only thing that decides whether the connection is accepted. Returning <c>true</c>
        /// unconditionally disables certificate validation and removes the only protection against a man in the
        /// middle, so every https request of this client can be intercepted, read and modified by anyone on the
        /// network path. Only do that for a server whose certificate you control (a test server, or a pinned self
        /// signed certificate), and inside the callback prefer inspecting <c>sslPolicyErrors</c>, the presented
        /// chain and the host name instead of accepting everything.
        /// </para>
        /// <para>
        /// The callback (or the default validation) is used for every TLS connection, including the ones opened
        /// through a proxy: the proxy only transports the TLS bytes, and the certificate that is validated is
        /// always the certificate of the origin server.
        /// </para>
        /// </summary>
        public RemoteCertificateValidationCallback? ServerCertificateCustomValidationCallback { get; set; }

        /// <summary>
        /// How long the establishment of a connection may take, or <see cref="Timeout.InfiniteTimeSpan"/> to disable
        /// the limit.
        /// <para>
        /// It covers the whole establishment and not only the TCP connect: connecting to the proxy, the proxy
        /// handshake (CONNECT or SOCKS negotiation), the TCP connect when no proxy is used, and the TLS handshake all
        /// run inside the same period. When it elapses, the attempt fails with a <see cref="TimeoutException"/> and the
        /// socket is closed; a <see cref="OperationCanceledException"/> is only reported when the caller's
        /// <see cref="CancellationToken"/> was cancelled.
        /// </para>
        /// <para>
        /// It says nothing about how long a request may run: that is <see cref="ReadWriteTimeOut"/> (inactivity) and
        /// <see cref="RequestTimeout"/> (optional deadline).
        /// </para>
        /// </summary>
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The inactivity timeout of a request: the maximum time a single read or write may wait for the peer to make
        /// progress, or <see cref="Timeout.InfiniteTimeSpan"/> (also <see cref="TimeSpan.Zero"/> or a negative value)
        /// to disable it.
        /// <para>
        /// It is <b>not</b> a deadline for the response. Every successful read (or write) ends its own wait and starts
        /// a new one, so a server that keeps sending is allowed to take as long as it needs, even when the complete
        /// response takes much longer than this value; only a server that stops sending (a stalled response, a stalled
        /// TLS handshake is <see cref="ConnectTimeout"/>, a stalled proxy handshake is <see cref="ConnectTimeout"/>) is
        /// timed out. HTTP/1.1 applies it to every read and write of the exchange. HTTP/2 applies it to the byte
        /// stream of the connection: a request on a connection that received nothing for this period fails with a
        /// <see cref="TimeoutException"/> and its stream is reset, while the other streams of the connection are left
        /// alone and no new stream is put on that connection.
        /// </para>
        /// <para>
        /// It covers the upload of a request body as well. On HTTP/1.1 the body is written like any other data. On
        /// HTTP/2 every batch of DATA frames that is turned into frames counts as progress and starts a new period,
        /// so a body that keeps flowing never times out, while a peer that never widens the flow control window (or
        /// stops accepting bytes) fails the request with a <see cref="TimeoutException"/>; only that stream is reset,
        /// so the connection keeps serving the streams it already carries.
        /// </para>
        /// <para>
        /// A timeout is reported as <see cref="TimeoutException"/>. A connection whose transport read or write was cut
        /// in the middle is never reused, and an HTTP/2 connection that sent nothing for a whole period stops
        /// receiving new streams; cancelling the caller's <see cref="CancellationToken"/> is reported as
        /// <see cref="OperationCanceledException"/> instead, so the two cases stay distinguishable.
        /// </para>
        /// </summary>
        public TimeSpan ReadWriteTimeOut { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// An optional deadline for a complete request, including opening the connection, the proxy and TLS
        /// handshakes, the response body and any redirects that follow it, or <see cref="Timeout.InfiniteTimeSpan"/>
        /// (the default) to disable it.
        /// <para>
        /// Unlike <see cref="ReadWriteTimeOut"/> this is a total limit: a response that is delivered slowly enough to
        /// stay under the inactivity timeout still fails once this deadline elapses, with a
        /// <see cref="TimeoutException"/>. Use it for a hard upper bound on a request, and leave it disabled when the
        /// server is allowed to take as long as it keeps sending.
        /// </para>
        /// <para>
        /// Cancelling the caller's <see cref="CancellationToken"/> keeps taking precedence: it is reported as
        /// <see cref="OperationCanceledException"/> and never converted into a timeout.
        /// </para>
        /// </summary>
        public TimeSpan RequestTimeout { get; set; } = Timeout.InfiniteTimeSpan;

        #endregion

        /// <summary>
        /// Creates a new instance of <see cref="FetchClient"/> given a <paramref name="proxyClient"/>.
        /// If <paramref name="proxyClient"/> is null, <see cref="NoProxyClient"/> will be used.
        /// </summary>
        public FetchClient(ProxyClient? proxyClient = default)
        {
            Proxy = proxyClient ?? new NoProxyClient();

            Protocols = new HttpProtocolRegistry();
            Protocols.Register(new Http1ProtocolHandler());
            Protocols.Register(new Http2ProtocolHandler(Http2Options));

            rawRequests = new SynchronizedCollection<byte[]>(RawRequests);
            ConnectionPool = new HttpConnectionPool(Protocols, CreateConnectionAsync);
        }

        /// <summary>
        /// Asynchronously sends a <paramref name="request"/> and returns an <see cref="HttpResponse"/>.
        /// </summary>
        /// <param name="request">The request to send</param>
        /// <param name="cancellationToken">A cancellation token to cancel the operation</param>
        /// <exception cref="TimeoutException">
        /// The connection was not established within <see cref="ConnectTimeout"/>, the peer made no progress within
        /// <see cref="ReadWriteTimeOut"/>, or <see cref="RequestTimeout"/> elapsed. A cancelled
        /// <paramref name="cancellationToken"/> is reported as <see cref="OperationCanceledException"/> instead.
        /// </exception>
        public async Task<HttpResponse> SendAsync(HttpRequest request, CancellationToken cancellationToken = default)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (!AsyncTimeouts.IsEnabled(RequestTimeout))
            {
                return await SendAsync(request, 0, cancellationToken, cancellationToken).ConfigureAwait(false);
            }

            // The deadline covers the whole request (redirects included). The caller's token is kept separate so
            // that its cancellation is never reported as a timeout.
            using var deadline = new CancellationTokenSource(RequestTimeout);
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

            try
            {
                return await SendAsync(request, 0, operation.Token, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested &&
                                                        !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The request did not complete within the request timeout of {RequestTimeout}.", ex);
            }
        }

        private async Task<HttpResponse> SendAsync(HttpRequest request, int redirects,
            CancellationToken operationToken, CancellationToken cancellationToken)
        {
            if (redirects > MaxNumberOfRedirects)
            {
                throw new Exception("Maximum number of redirects exceeded");
            }

            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var sendOptions = new HttpSendOptions
            {
                ReadResponseContent = ReadResponseContent,
                ReadWriteTimeout = ReadWriteTimeOut,
                RawRequests = rawRequests
            };

            HttpResponse response;

            // A draining HTTP/2 connection (GOAWAY) is never selected again by the pool, so repeating the request
            // opens (or joins) a fresh connection. Only failures that are safe to repeat are retried.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // The lease is the only owner of the connection for the duration of this request. Concurrent
                    // requests lease other connections (HTTP/1.1) or other streams (HTTP/2), so disposing the lease
                    // can never affect them.
                    using var lease = await ConnectionPool.AcquireAsync(request, VersionPolicy, operationToken)
                        .ConfigureAwait(false);

                    response = await lease.Handler
                        .SendAsync(request, lease.Connection, sendOptions, operationToken)
                        .ConfigureAwait(false);

                    break;
                }
                catch (Exception ex) when (attempt < MaxAutomaticRetries &&
                                           !operationToken.IsCancellationRequested &&
                                           IsSafeToRetry(request, ex))
                {
                    // Exponential backoff with jitter: when a server answers ENHANCE_YOUR_CALM, retrying at once
                    // from every request at the same time only provokes the next GOAWAY.
                    int delay = RetryBaseDelayMs * (1 << attempt) + Random.Shared.Next(0, RetryBaseDelayMs);
                    await Task.Delay(delay, operationToken).ConfigureAwait(false);
                }
            }

            try
            {
                // Optionally perform auto redirection on 3xx response
                if (response.HasRedirect && AllowAutoRedirect)
                {
                    if (string.IsNullOrEmpty(response.Location))
                    {
                        throw new Exception($"Status code was {(int)response.StatusCode} but no Location header received. " + $"Disable auto redirect and try again.");
                    }

                    Uri.TryCreate(response.Location, UriKind.RelativeOrAbsolute, out var newLocation);

                    var redirectUri = newLocation!.IsAbsoluteUri
                        ? newLocation
                        : new Uri(request.Uri, newLocation);

                    // If not 307, change the method to GET
                    if (response.StatusCode != HttpStatusCode.RedirectKeepVerb)
                    {
                        request.Method = HttpMethod.Get;
                        request.Content = null;
                    }

                    // Adjust the request if the host is different
                    if (request.Uri.Host != redirectUri.Host)
                    {
                        // This is needed otherwise if the Host header was set manually
                        // it will keep the previous one after a domain switch
                        if (request.HeaderExists("Host", out var hostHeaderName))
                        {
                            request.Headers.Remove(hostHeaderName!);
                        }

                        // Remove additional headers that could cause trouble
                        request.Headers.Remove("Origin");
                    }

                    // Set the new URI
                    request.Uri = redirectUri;

                    // Dispose the previous response
                    response.Dispose();

                    // Perform a new request
                    return await SendAsync(request, redirects + 1, operationToken, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                response.Dispose();
                throw;
            }

            return response;
        }

        /// <summary>
        /// How many times a request is sent again automatically when it failed in a way that is safe to repeat
        /// (see <see cref="IsSafeToRetry"/>). Set to 0 to disable. The default is 3.
        /// </summary>
        public int MaxAutomaticRetries { get; set; } = 3;

        private const int RetryBaseDelayMs = 200;

        /// <summary>
        /// A request may be repeated when the server provably never processed it (RFC 9113, 6.8 and 8.7: a stream
        /// above the last stream id of a GOAWAY, or REFUSED_STREAM), or when the connection broke while the request
        /// was in flight and the method is idempotent (RFC 9110, 9.2.2).
        /// </summary>
        private static bool IsSafeToRetry(HttpRequest request, Exception ex)
        {
            if (ex is Http2Exception { IsRetryable: true })
            {
                return true;
            }

            // A malformed response is deterministic: sending the same request again only repeats the violation.
            // Connection level HTTP/2 errors are protocol violations of the peer for the same reason.
            bool connectionBroke = ex is IOException && ex is not Http1ProtocolException;

            return connectionBroke && IsIdempotent(request.Method);
        }

        private static bool IsIdempotent(HttpMethod method)
            => method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options ||
               method == HttpMethod.Put || method == HttpMethod.Delete || method == HttpMethod.Trace;

        /// <summary>
        /// Opens a connection for a request. The pool calls this when it needs a new connection for an origin.
        /// The returned connection is owned by the pool from that moment on.
        /// <para>
        /// The complete establishment — the proxy connect and handshake, the TCP connect and the TLS handshake — runs
        /// inside <see cref="ConnectTimeout"/>, so none of those phases can hang while the others are bounded.
        /// </para>
        /// </summary>
        private async Task<HttpConnectionResult> CreateConnectionAsync(Uri uri, Version requestedVersion,
            IReadOnlyList<IHttpProtocolHandler> candidates, CancellationToken cancellationToken)
        {
            CancellationTokenSource? timeout = null;
            CancellationTokenSource? linked = null;

            if (AsyncTimeouts.IsEnabled(ConnectTimeout))
            {
                timeout = new CancellationTokenSource(ConnectTimeout);
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            }

            try
            {
                // One token for every phase of the establishment: the proxy handshake and the TLS handshake are as
                // bounded as the TCP connect is.
                var establishmentToken = linked?.Token ?? cancellationToken;

                return await EstablishAsync(uri, requestedVersion, candidates, establishmentToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The connect timeout elapsed and no caller asked for a cancellation: report the phase that failed
                // instead of an indistinguishable cancellation.
                throw new TimeoutException(
                    $"The connection to {uri.Authority} was not established within the connect timeout of {ConnectTimeout}.",
                    ex);
            }
            finally
            {
                linked?.Dispose();
                timeout?.Dispose();
            }
        }

        private async Task<HttpConnectionResult> EstablishAsync(Uri uri, Version requestedVersion,
            IReadOnlyList<IHttpProtocolHandler> candidates, CancellationToken cancellationToken)
        {
            // Get the stream from the proxies TcpClient
            var tcpClient = await Proxy.ConnectAsync(uri.Host, uri.Port, ReadWriteTimeOut, ReadWriteTimeOut, ConnectTimeout, null, cancellationToken);
            var networkStream = tcpClient.GetStream();

            Stream stream = networkStream;
            bool isTls = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
            SslApplicationProtocol negotiatedProtocol = default;

            // If https, set up a TLS stream
            if (isTls)
            {
                var sslStream = new SslStream(networkStream, false, ServerCertificateCustomValidationCallback);
                stream = sslStream;

                try
                {
                    var sslOptions = new SslClientAuthenticationOptions
                    {
                        TargetHost = uri.Host,
                        EnabledSslProtocols = SslProtocols,
                        ApplicationProtocols = Protocols.GetAlpnProtocols(candidates)
                    };

                    if (UseCustomCipherSuites && !OperatingSystem.IsWindows())
                    {
                        sslOptions.CipherSuitesPolicy = new CipherSuitesPolicy(AllowedCipherSuites);
                    }

                    await sslStream.AuthenticateAsClientAsync(sslOptions, cancellationToken).ConfigureAwait(false);
                    negotiatedProtocol = sslStream.NegotiatedApplicationProtocol;
                }
                catch (Exception ex)
                {
                    sslStream.Dispose();
                    tcpClient.Close();
                    networkStream.Dispose();

                    if (ex is IOException || ex is AuthenticationException)
                    {
                        throw new ProxyException("Failed SSL connect", ex);
                    }

                    throw;
                }
            }

            var connection = new HttpConnection(uri, tcpClient, networkStream, stream, isTls, negotiatedProtocol);

            try
            {
                // What the server agreed to (ALPN) decides which protocol runs on this connection
                var handler = Protocols.Select(candidates, requestedVersion, isTls, negotiatedProtocol);
                return new HttpConnectionResult(connection, handler);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            ConnectionPool.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
