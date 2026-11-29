using System.Net.Sockets;

namespace MVNet.Transport
{
    /// <summary>
    /// Owns the physical stream of a connection and is the only component allowed to perform I/O on it.
    /// <para>
    /// Reads and writes are guarded by two independent gates. A component that needs to read (or write) acquires
    /// a <see cref="TransportLease"/> and keeps it for as long as the logical operation lasts, so a sequence of
    /// reads (or writes) cannot be interleaved with the I/O of another component. This is what the framework
    /// requires: <see cref="System.Net.Security.SslStream"/> forbids two pending read operations and two pending
    /// write operations at the same time.
    /// </para>
    /// <para>
    /// Protocols that multiplex (HTTP/2, WebSocket, QUIC based protocols) only need a single long lived reader and
    /// short lived writer leases; protocols that own the connection exclusively (HTTP/1.1) take a lease covering the
    /// complete request/response exchange. The transport knows nothing about either of them.
    /// </para>
    /// </summary>
    public sealed class TransportConnection : IDisposable
    {
        private readonly Stream stream;
        private readonly SemaphoreSlim readGate = new(1, 1);
        private readonly SemaphoreSlim writeGate = new(1, 1);
        private readonly CancellationTokenSource lifetime = new();
        private int disposed;
        private int faulted;

        public TransportConnection(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            this.stream = stream;
        }

        /// <summary>
        /// Whether the transport (and therefore the underlying stream) has been closed.
        /// </summary>
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        /// <summary>
        /// Cancelled when the transport is disposed, so that pending waits can be aborted.
        /// </summary>
        public CancellationToken Closed => lifetime.Token;

        /// <summary>
        /// Whether an operation on this transport failed in a way that leaves the byte stream in an unknown state
        /// (a read or write that stopped making progress and had to be cancelled).
        /// <para>
        /// A faulted transport must never be returned to the pool: the bytes that are still in flight cannot be
        /// matched with a response any more.
        /// </para>
        /// </summary>
        public bool IsFaulted => Volatile.Read(ref faulted) != 0;

        /// <summary>
        /// Records that the byte stream is no longer usable, for example because an I/O operation timed out and was
        /// cancelled in the middle of a message.
        /// </summary>
        internal void MarkFaulted() => Interlocked.Exchange(ref faulted, 1);

        /// <summary>
        /// Acquires the exclusive read lock. The returned lease must be disposed to release it.
        /// </summary>
        public Task<TransportLease> AcquireReadAsync(CancellationToken cancellationToken)
            => AcquireAsync(read: true, write: false, cancellationToken);

        /// <summary>
        /// Acquires the exclusive write lock. The returned lease must be disposed to release it.
        /// </summary>
        public Task<TransportLease> AcquireWriteAsync(CancellationToken cancellationToken)
            => AcquireAsync(read: false, write: true, cancellationToken);

        /// <summary>
        /// Acquires both locks, for protocols where one component owns the connection for a complete exchange.
        /// </summary>
        public Task<TransportLease> AcquireExclusiveAsync(CancellationToken cancellationToken)
            => AcquireAsync(read: true, write: true, cancellationToken);

        internal async Task<TransportLease> AcquireAsync(bool read, bool write, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            // Waiting is bounded by the caller's token and by the lifetime of the connection: a connection that is
            // torn down must never leave a caller waiting forever for a lock.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);

            if (read)
            {
                await WaitAsync(readGate, linked.Token, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (write)
                {
                    await WaitAsync(writeGate, linked.Token, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                if (read)
                {
                    readGate.Release();
                }

                throw;
            }

            if (IsDisposed)
            {
                Release(read, write);
                throw new ObjectDisposedException(nameof(TransportConnection),
                    "The connection was closed while waiting for the I/O lock.");
            }

            return new TransportLease(this, stream, read, write);
        }

        private async Task WaitAsync(SemaphoreSlim gate, CancellationToken linkedToken,
            CancellationToken cancellationToken)
        {
            try
            {
                await gate.WaitAsync(linkedToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested &&
                                                     !cancellationToken.IsCancellationRequested)
            {
                // The connection was closed while we were waiting, so report a closed connection instead of a
                // cancellation the caller never asked for.
                throw new ObjectDisposedException(nameof(TransportConnection),
                    "The connection was closed while waiting for the I/O lock.");
            }
        }

        internal void Release(bool read, bool write)
        {
            if (write)
            {
                writeGate.Release();
            }

            if (read)
            {
                readGate.Release();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            // Cancel first so that waiters and pending operations observe the shutdown, then close the stream.
            try
            {
                lifetime.Cancel();
            }
            catch (AggregateException)
            {
                // A cancellation callback failed; the stream is closed below anyway.
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                stream.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
            {
                // Closing a socket that the peer already closed is not an error.
            }
        }
    }
}
