using System.Net.Security;
using MVNet.Protocols.Http2;
using MVNet.Transport;

namespace MVNet.Protocols
{
    /// <summary>
    /// The result of establishing a connection: the connection itself and the protocol handler that has to be
    /// used on it (decided by ALPN or by the prior-knowledge rule).
    /// </summary>
    public readonly struct HttpConnectionResult
    {
        public HttpConnectionResult(HttpConnection connection, IHttpProtocolHandler handler)
        {
            Connection = connection ?? throw new ArgumentNullException(nameof(connection));
            Handler = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public HttpConnection Connection { get; }

        public IHttpProtocolHandler Handler { get; }
    }

    /// <summary>
    /// Opens a new connection to <paramref name="uri"/> for the given candidates.
    /// </summary>
    public delegate Task<HttpConnectionResult> HttpConnectionFactory(Uri uri, Version requestedVersion,
        IReadOnlyList<IHttpProtocolHandler> candidates, CancellationToken cancellationToken);

    /// <summary>
    /// A lease on a connection.
    /// <para>
    /// Multiplexed connections (HTTP/2) are shared by any number of concurrent requests: disposing the lease does
    /// not do anything, since the individual streams are independent.
    /// </para>
    /// <para>
    /// Exclusive connections (HTTP/1.1) are leased to exactly one request at a time. Disposing the lease returns
    /// the connection to the pool when it is still healthy and reusable, and closes it otherwise.
    /// </para>
    /// </summary>
    public sealed class HttpConnectionLease : IDisposable
    {
        private readonly HttpConnectionPool pool;
        private readonly PooledOrigin origin;
        private int disposed;

        internal HttpConnectionLease(HttpConnectionPool pool, PooledOrigin origin, HttpConnection connection,
            IHttpProtocolHandler handler, bool multiplexed)
        {
            this.pool = pool;
            this.origin = origin;
            Connection = connection;
            Handler = handler;
            IsMultiplexed = multiplexed;
        }

        /// <summary>
        /// The leased connection.
        /// </summary>
        public HttpConnection Connection { get; }

        /// <summary>
        /// The protocol handler to use on the connection.
        /// </summary>
        public IHttpProtocolHandler Handler { get; }

        /// <summary>
        /// Whether several requests share this connection (HTTP/2) instead of owning it exclusively (HTTP/1.1).
        /// </summary>
        public bool IsMultiplexed { get; }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            pool.Release(origin, Connection, IsMultiplexed);
        }
    }

    /// <summary>
    /// Keeps track of the connections of a <see cref="FetchClient"/>.
    /// <para>
    /// Connections are grouped by origin (scheme, host and port). HTTP/1.1 connections are exclusive: at most
    /// <see cref="MaxConnectionsPerOrigin"/> of them are open per origin, each of them is used by one request at a
    /// time, and a healthy connection is put back into the pool so that the next request does not have to pay for a
    /// new TCP/TLS handshake. HTTP/2 connections are multiplexed: one connection serves all concurrent requests of
    /// an origin, each request using its own stream.
    /// </para>
    /// </summary>
    public sealed class HttpConnectionPool : IDisposable
    {
        private readonly HttpProtocolRegistry protocols;
        private readonly HttpConnectionFactory factory;
        private readonly object sync = new();
        private readonly Dictionary<OriginKey, PooledOrigin> origins = new();
        private int disposed;

        public HttpConnectionPool(HttpProtocolRegistry protocols, HttpConnectionFactory factory)
        {
            ArgumentNullException.ThrowIfNull(protocols);
            ArgumentNullException.ThrowIfNull(factory);

            this.protocols = protocols;
            this.factory = factory;
        }

        /// <summary>
        /// The maximum number of connections that may be open at the same time for one origin.
        /// This only limits exclusive (HTTP/1.1) connections; HTTP/2 connections are shared.
        /// </summary>
        public int MaxConnectionsPerOrigin { get; set; } = 64;

        /// <summary>
        /// How many HTTP/2 connections are used per origin. Requests are distributed over them round-robin.
        /// <para>
        /// The default (1) multiplexes everything over one connection, as browsers do. All streams then share one TCP
        /// congestion window, so many large concurrent downloads can be slower than over separate connections; a
        /// higher value trades additional handshakes for more parallel throughput.
        /// </para>
        /// </summary>
        public int Http2ConnectionsPerOrigin { get; set; } = 1;

        /// <summary>
        /// The maximum number of idle (reusable) connections kept per origin.
        /// </summary>
        public int MaxIdleConnectionsPerOrigin { get; set; } = 8;

        /// <summary>
        /// Whether the pool has been disposed.
        /// </summary>
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        /// <summary>
        /// Acquires a connection for <paramref name="request"/>, opening one when no suitable pooled connection
        /// exists.
        /// </summary>
        public async Task<HttpConnectionLease> AcquireAsync(HttpRequest request, HttpVersionPolicy versionPolicy,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            var uri = request.Uri;
            var candidates = protocols.GetCandidates(request.Version, versionPolicy);
            var origin = GetOrigin(uri, 0);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, origin.Closed);
            var token = linked.Token;

            bool mayUseHttp2 = candidates.Any(h => h.Version.Major >= 2);
            bool mayUseHttp1 = candidates.Any(h => h.Version.Major == 1);

            // Every additional HTTP/2 connection lives in its own shard of the origin. An origin that turned out to
            // speak only HTTP/1.1 stays in the first shard, so that MaxConnectionsPerOrigin keeps applying to it.
            int shards = Http2ConnectionsPerOrigin;
            if (mayUseHttp2 && shards > 1 && !origin.Http2Unavailable)
            {
                origin = GetOrigin(uri, (int)(origin.NextSequence() % (uint)shards));
            }

            // 1. A multiplexed connection can serve this request without waiting for anything.
            if (mayUseHttp2 && origin.TryGetMultiplexed(out var multiplexed))
            {
                return new HttpConnectionLease(this, origin, multiplexed.Connection, multiplexed.Handler, multiplexed: true);
            }

            // 2. Exclusive (HTTP/1.1) path: take a concurrency slot, then an idle connection or a new one.
            if (mayUseHttp1)
            {
                await origin.Slots.WaitAsync(token).ConfigureAwait(false);

                bool leaseOwnsSlot = false;
                try
                {
                    var idle = TakeUsableIdle(origin);
                    if (idle != null)
                    {
                        leaseOwnsSlot = true;
                        return new HttpConnectionLease(this, origin, idle, idle.Handler!, multiplexed: false);
                    }

                    // Another request may have established the multiplexed connection while we waited for a slot.
                    if (mayUseHttp2 && origin.TryGetMultiplexed(out multiplexed))
                    {
                        return new HttpConnectionLease(this, origin, multiplexed.Connection, multiplexed.Handler, multiplexed: true);
                    }

                    HttpConnectionResult result;

                    if (mayUseHttp2 && !origin.Http2Unavailable)
                    {
                        // Only one request at a time establishes the connection that may turn out to be
                        // multiplexed, so a burst of concurrent requests does not open a connection each.
                        await origin.ConnectGate.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (origin.TryGetMultiplexed(out multiplexed))
                            {
                                return new HttpConnectionLease(this, origin, multiplexed.Connection, multiplexed.Handler, multiplexed: true);
                            }

                            result = await CreateAsync(origin, uri, request.Version, candidates, token).ConfigureAwait(false);

                            if (result.Handler.Version.Major >= 2)
                            {
                                // The connection must be published while the gate is still held, otherwise the
                                // requests waiting on the gate would not see it and would open their own.
                                var created = await PromoteToMultiplexedAsync(origin, result).ConfigureAwait(false);
                                return new HttpConnectionLease(this, origin, created.Connection, created.Handler, multiplexed: true);
                            }

                            origin.MarkHttp2Unavailable(true);
                        }
                        finally
                        {
                            origin.ConnectGate.Release();
                        }
                    }
                    else
                    {
                        result = await CreateAsync(origin, uri, request.Version, candidates, token).ConfigureAwait(false);

                        if (result.Handler.Version.Major >= 2)
                        {
                            var created = await PromoteToMultiplexedAsync(origin, result).ConfigureAwait(false);
                            return new HttpConnectionLease(this, origin, created.Connection, created.Handler, multiplexed: true);
                        }
                    }

                    leaseOwnsSlot = true;
                    return new HttpConnectionLease(this, origin, result.Connection, result.Handler, multiplexed: false);
                }
                finally
                {
                    if (!leaseOwnsSlot)
                    {
                        origin.Slots.Release();
                    }
                }
            }

            // 3. HTTP/2 only (for example RequestVersionExact with version 2.0).
            await origin.ConnectGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (origin.TryGetMultiplexed(out multiplexed))
                {
                    return new HttpConnectionLease(this, origin, multiplexed.Connection, multiplexed.Handler, multiplexed: true);
                }

                var result = await CreateAsync(origin, uri, request.Version, candidates, token).ConfigureAwait(false);

                if (result.Handler.Version.Major < 2)
                {
                    result.Connection.Dispose();
                    origin.Forget(result.Connection);
                    throw new NotSupportedException(
                        $"The server answered with {result.Handler.Name}, which cannot be used for HTTP/{request.Version}.");
                }

                var created = await PromoteToMultiplexedAsync(origin, result).ConfigureAwait(false);
                return new HttpConnectionLease(this, origin, created.Connection, created.Handler, multiplexed: true);
            }
            finally
            {
                origin.ConnectGate.Release();
            }
        }

        private async Task<HttpConnectionResult> CreateAsync(PooledOrigin origin, Uri uri, Version requestedVersion,
            IReadOnlyList<IHttpProtocolHandler> candidates, CancellationToken cancellationToken)
        {
            var result = await factory(uri, requestedVersion, candidates, cancellationToken).ConfigureAwait(false);

            result.Connection.Handler = result.Handler;
            origin.Track(result.Connection);

            return result;
        }

        private async Task<MultiplexedEntry> PromoteToMultiplexedAsync(PooledOrigin origin, HttpConnectionResult result)
        {
            if (origin.TryGetMultiplexed(out var existing))
            {
                // Another request won the race; the connection we just opened is redundant.
                result.Connection.Dispose();
                origin.Forget(result.Connection);
                return existing;
            }

            var options = result.Handler is Http2ProtocolHandler handler ? handler.Options : new Http2Options();
            var http2 = new Http2Connection(result.Connection.Transport, options);
            result.Connection.MultiplexedConnection = http2;

            var entry = new MultiplexedEntry(result.Connection, result.Handler, http2);
            http2.Closed += closed => origin.RemoveMultiplexed(entry);

            try
            {
                await http2.StartAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                result.Connection.Dispose();
                origin.Forget(result.Connection);
                throw;
            }

            if (!origin.SetMultiplexed(entry))
            {
                // Another request published its connection first; use that one.
                http2.Dispose();
                result.Connection.Dispose();
                origin.Forget(result.Connection);

                if (origin.TryGetMultiplexed(out existing))
                {
                    return existing;
                }

                throw new InvalidOperationException("The multiplexed HTTP/2 connection disappeared while it was being established.");
            }

            return entry;
        }

        private HttpConnection? TakeUsableIdle(PooledOrigin origin)
        {
            while (origin.TryTakeIdle(out var idle))
            {
                if (!idle.IsDisposed)
                {
                    return idle;
                }

                origin.Forget(idle);
            }

            return null;
        }

        private PooledOrigin GetOrigin(Uri uri, int shard)
        {
            var key = OriginKey.From(uri) with { Shard = shard };

            lock (sync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);

                if (!origins.TryGetValue(key, out var origin))
                {
                    origin = new PooledOrigin(MaxConnectionsPerOrigin);
                    origins.Add(key, origin);
                }

                return origin;
            }
        }

        internal void Release(PooledOrigin origin, HttpConnection connection, bool multiplexed)
        {
            if (multiplexed)
            {
                // Streams are independent; the shared connection stays in the pool.
                return;
            }

            try
            {
                if (IsDisposed || origin.IsClosed || connection.IsDisposed || !connection.IsReusable)
                {
                    connection.Dispose();
                    origin.Forget(connection);
                    return;
                }

                if (!origin.TryAddIdle(connection, MaxIdleConnectionsPerOrigin, out var evicted))
                {
                    connection.Dispose();
                    origin.Forget(connection);
                }

                evicted?.Dispose();
                if (evicted != null)
                {
                    origin.Forget(evicted);
                }
            }
            finally
            {
                origin.Slots.Release();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            PooledOrigin[] all;

            lock (sync)
            {
                all = origins.Values.ToArray();
                origins.Clear();
            }

            foreach (var origin in all)
            {
                origin.Dispose();
            }
        }

        private readonly record struct OriginKey(string Scheme, string Host, int Port, int Shard = 0)
        {
            public static OriginKey From(Uri uri)
                => new(uri.Scheme.ToLowerInvariant(), uri.Host.ToLowerInvariant(), uri.Port);
        }
    }

    /// <summary>
    /// The per-origin part of the pool: idle exclusive connections, the shared multiplexed connection, the
    /// concurrency slots and the lifetime of everything that belongs to the origin.
    /// </summary>
    internal sealed class PooledOrigin : IDisposable
    {
        private readonly object sync = new();
        private readonly List<HttpConnection> idle = new();
        private readonly HashSet<HttpConnection> live = new();
        private readonly CancellationTokenSource closed = new();
        private MultiplexedEntry? multiplexed;
        private bool http2Unavailable;
        private int disposed;

        public PooledOrigin(int maxConnections)
        {
            Slots = new SemaphoreSlim(maxConnections, maxConnections);
        }

        private int sequence = -1;

        public uint NextSequence() => unchecked((uint)Interlocked.Increment(ref sequence));

        public SemaphoreSlim Slots { get; }

        public SemaphoreSlim ConnectGate { get; } = new(1, 1);

        public CancellationToken Closed => closed.Token;

        public bool IsClosed => Volatile.Read(ref disposed) != 0;

        public bool Http2Unavailable
        {
            get
            {
                lock (sync)
                {
                    return http2Unavailable;
                }
            }
        }

        public void MarkHttp2Unavailable(bool unavailable)
        {
            if (!unavailable)
            {
                return;
            }

            lock (sync)
            {
                http2Unavailable = true;
            }
        }

        public void Track(HttpConnection connection)
        {
            lock (sync)
            {
                live.Add(connection);
            }
        }

        public void Forget(HttpConnection connection)
        {
            lock (sync)
            {
                live.Remove(connection);
                idle.Remove(connection);
            }
        }

        public bool TryTakeIdle(out HttpConnection connection)
        {
            lock (sync)
            {
                if (idle.Count > 0)
                {
                    connection = idle[^1];
                    idle.RemoveAt(idle.Count - 1);
                    return true;
                }
            }

            connection = null!;
            return false;
        }

        public bool TryAddIdle(HttpConnection connection, int maxIdle, out HttpConnection? evicted)
        {
            lock (sync)
            {
                evicted = null;

                if (maxIdle <= 0)
                {
                    return false;
                }

                if (idle.Count >= maxIdle)
                {
                    evicted = idle[0];
                    idle.RemoveAt(0);
                    live.Remove(evicted);
                }

                idle.Add(connection);
                return true;
            }
        }

        public bool TryGetMultiplexed(out MultiplexedEntry entry)
        {
            lock (sync)
            {
                // A connection that received GOAWAY (draining) or closed can no longer carry a new stream: it is
                // never selected, but it keeps serving the streams it already owns until they are done.
                if (multiplexed is { } current &&
                    !current.Connection.IsDisposed &&
                    !current.Http2.IsClosed &&
                    current.Http2.CanOpenStream)
                {
                    entry = current;
                    return true;
                }
            }

            entry = default;
            return false;
        }

        public bool SetMultiplexed(MultiplexedEntry entry)
        {
            lock (sync)
            {
                if (multiplexed is { } current)
                {
                    bool usable = !current.Connection.IsDisposed && !current.Http2.IsClosed &&
                                  current.Http2.CanOpenStream;

                    if (usable)
                    {
                        // Another request published a usable connection first; this one is redundant.
                        return false;
                    }

                    // The current entry received GOAWAY (or closed): it can never carry a new stream again, so it is
                    // dropped from selection to let a fresh connection replace it. It is NOT disposed here: it still
                    // owns the streams the server accepted, which have to run to completion. It stays in `live` and
                    // is disposed when its own Closed event fires (or with the origin).
                    multiplexed = null;
                }

                multiplexed = entry;
                live.Add(entry.Connection);
                return true;
            }
        }

        /// <summary>
        /// Called once when the HTTP/2 state of <paramref name="entry"/> has closed (no stream is left). The entry is
        /// removed from selection when it is still the current one, and its connection, which held the socket and the
        /// multiplexed state, is disposed exactly once.
        /// </summary>
        public void RemoveMultiplexed(MultiplexedEntry entry)
        {
            bool dispose;

            lock (sync)
            {
                if (multiplexed is { } current && ReferenceEquals(current.Http2, entry.Http2))
                {
                    multiplexed = null;
                }

                // The entry may already have been superseded by a newer connection: it is no longer selectable,
                // but it still owns its socket, so this is the only place that releases those resources.
                dispose = live.Remove(entry.Connection);
            }

            if (dispose)
            {
                entry.Connection.Dispose();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            HttpConnection[] connections;

            lock (sync)
            {
                connections = live.ToArray();
                live.Clear();
                idle.Clear();
                multiplexed = null;
            }

            // Cancelling aborts waiting acquisitions; closing the connections aborts pending I/O, so a disposed
            // client can never leave a request hanging.
            try
            {
                closed.Cancel();
            }
            catch (AggregateException)
            {
            }

            foreach (var connection in connections)
            {
                connection.Dispose();
            }
        }
    }

    internal readonly record struct MultiplexedEntry(HttpConnection Connection, IHttpProtocolHandler Handler,
        Http2Connection Http2);
}
