using MVNet.Helpers;

namespace MVNet.Transport
{
    /// <summary>
    /// An exclusive hold on the read and/or write side of a <see cref="TransportConnection"/>.
    /// While the lease is alive no other component can perform the same operation on the connection, so a
    /// sequence of reads (a frame, a header block, a response body) stays consistent.
    /// Dispose the lease to release it.
    /// </summary>
    public sealed class TransportLease : IDisposable
    {
        private readonly TransportConnection owner;
        private readonly Stream stream;
        private readonly bool read;
        private readonly bool write;
        private int released;

        internal TransportLease(TransportConnection owner, Stream stream, bool read, bool write)
        {
            this.owner = owner;
            this.stream = stream;
            this.read = read;
            this.write = write;
        }

        /// <summary>
        /// Whether this lease allows reading.
        /// </summary>
        public bool CanRead => read;

        /// <summary>
        /// Whether this lease allows writing.
        /// </summary>
        public bool CanWrite => write;

        /// <summary>
        /// Reads from the connection without a timeout.
        /// </summary>
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            => ReadAsync(buffer, Timeout.InfiniteTimeSpan, cancellationToken);

        /// <summary>
        /// Reads from the connection.
        /// <para>
        /// <paramref name="inactivityTimeout"/> bounds this single read, so it is an inactivity timeout: every read
        /// that returns data ends its own wait, which means a body that keeps arriving never times out even when the
        /// complete response takes much longer than the timeout. A timeout fails with
        /// <see cref="TimeoutException"/> and marks the connection as unusable, because the state of the stream is
        /// unknown after a cancelled read. Cancelling <paramref name="cancellationToken"/> is reported as
        /// <see cref="OperationCanceledException"/> instead.
        /// </para>
        /// </summary>
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan inactivityTimeout,
            CancellationToken cancellationToken)
        {
            ThrowIfReleased();
            if (!read)
            {
                throw new InvalidOperationException("This lease does not hold the read side of the connection.");
            }

            if (!AsyncTimeouts.IsEnabled(inactivityTimeout))
            {
                return await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                return await AsyncTimeouts
                    .RunAsync(token => stream.ReadAsync(buffer, token), inactivityTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                owner.MarkFaulted();
                throw;
            }
        }

        /// <summary>
        /// Reads exactly <paramref name="buffer"/>.Length bytes, or throws <see cref="EndOfStreamException"/>
        /// if the peer closes the connection first.
        /// </summary>
        public ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
            => ReadExactlyAsync(buffer, Timeout.InfiniteTimeSpan, cancellationToken);

        /// <summary>
        /// Reads exactly <paramref name="buffer"/>.Length bytes, bounding every individual read with
        /// <paramref name="inactivityTimeout"/> (see <see cref="ReadAsync(Memory{byte}, TimeSpan, CancellationToken)"/>).
        /// </summary>
        public async ValueTask ReadExactlyAsync(Memory<byte> buffer, TimeSpan inactivityTimeout,
            CancellationToken cancellationToken)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await ReadAsync(buffer.Slice(offset), inactivityTimeout, cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The connection was closed in the middle of an operation.");
                }

                offset += read;
            }
        }

        /// <summary>
        /// Writes to the connection without a timeout. The complete write is covered by the lease, so it can never
        /// overlap with another write.
        /// </summary>
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
            => WriteAsync(buffer, Timeout.InfiniteTimeSpan, cancellationToken);

        /// <summary>
        /// Writes to the connection, bounding the write with an inactivity timeout: a peer that stops accepting
        /// bytes is reported as <see cref="TimeoutException"/> and the connection is marked as unusable.
        /// </summary>
        public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, TimeSpan inactivityTimeout,
            CancellationToken cancellationToken)
        {
            ThrowIfReleased();
            if (!write)
            {
                throw new InvalidOperationException("This lease does not hold the write side of the connection.");
            }

            if (!AsyncTimeouts.IsEnabled(inactivityTimeout))
            {
                await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                await AsyncTimeouts
                    .RunAsync(token => stream.WriteAsync(buffer, token), inactivityTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                owner.MarkFaulted();
                throw;
            }
        }

        /// <summary>
        /// Flushes buffered data of the connection without a timeout.
        /// </summary>
        public ValueTask FlushAsync(CancellationToken cancellationToken)
            => FlushAsync(Timeout.InfiniteTimeSpan, cancellationToken);

        /// <summary>
        /// Flushes buffered data of the connection, bounded by an inactivity timeout.
        /// </summary>
        public async ValueTask FlushAsync(TimeSpan inactivityTimeout, CancellationToken cancellationToken)
        {
            ThrowIfReleased();
            if (!write)
            {
                throw new InvalidOperationException("This lease does not hold the write side of the connection.");
            }

            if (!AsyncTimeouts.IsEnabled(inactivityTimeout))
            {
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                await AsyncTimeouts
                    .RunAsync(token => new ValueTask(stream.FlushAsync(token)), inactivityTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                owner.MarkFaulted();
                throw;
            }
        }

        private void ThrowIfReleased()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref released) != 0, this);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            owner.Release(read, write);
        }
    }
}
