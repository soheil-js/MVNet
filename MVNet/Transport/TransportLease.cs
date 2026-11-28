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
        /// Reads from the connection.
        /// </summary>
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            ThrowIfReleased();
            if (!read)
            {
                throw new InvalidOperationException("This lease does not hold the read side of the connection.");
            }

            return stream.ReadAsync(buffer, cancellationToken);
        }

        /// <summary>
        /// Reads exactly <paramref name="buffer"/>.Length bytes, or throws <see cref="EndOfStreamException"/>
        /// if the peer closes the connection first.
        /// </summary>
        public async ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await ReadAsync(buffer.Slice(offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The connection was closed in the middle of an operation.");
                }

                offset += read;
            }
        }

        /// <summary>
        /// Writes to the connection. The complete write is covered by the lease, so it can never overlap with
        /// another write.
        /// </summary>
        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            ThrowIfReleased();
            if (!write)
            {
                throw new InvalidOperationException("This lease does not hold the write side of the connection.");
            }

            return stream.WriteAsync(buffer, cancellationToken);
        }

        /// <summary>
        /// Flushes buffered data of the connection.
        /// </summary>
        public ValueTask FlushAsync(CancellationToken cancellationToken)
        {
            ThrowIfReleased();
            if (!write)
            {
                throw new InvalidOperationException("This lease does not hold the write side of the connection.");
            }

            return new ValueTask(stream.FlushAsync(cancellationToken));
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
