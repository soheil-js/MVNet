namespace MVNet.Transport
{
    /// <summary>
    /// A contiguous buffer over a read lease. It gives protocol parsers a "look at what is available, consume a
    /// prefix, ask for more" API without copying, which keeps request/response boundaries exact: the number of
    /// bytes consumed is always known, so a connection can safely be reused when everything was consumed.
    /// </summary>
    public sealed class TransportReadBuffer
    {
        private const int DefaultSize = 8 * 1024;
        private const int MaxSize = 1024 * 1024;

        private readonly TransportLease lease;
        private readonly TimeSpan readTimeout;
        private byte[] buffer;
        private int start;
        private int end;
        private bool endOfStream;

        /// <summary>
        /// Creates a buffer over <paramref name="lease"/>.
        /// </summary>
        /// <param name="lease">The read side of the connection.</param>
        /// <param name="initialSize">The initial size of the buffer.</param>
        /// <param name="readTimeout">
        /// The inactivity timeout of every read (see
        /// <see cref="TransportLease.ReadAsync(Memory{byte}, TimeSpan, CancellationToken)"/>), or
        /// <see cref="Timeout.InfiniteTimeSpan"/> to wait for as long as the server takes. Because the wait is per
        /// read, a body that keeps arriving never times out, no matter how long the whole body takes.
        /// </param>
        public TransportReadBuffer(TransportLease lease, int initialSize = DefaultSize,
            TimeSpan readTimeout = default)
        {
            ArgumentNullException.ThrowIfNull(lease);
            if (!lease.CanRead)
            {
                throw new ArgumentException("The lease must hold the read side of the connection.", nameof(lease));
            }

            this.lease = lease;
            this.readTimeout = readTimeout;
            buffer = new byte[Math.Clamp(initialSize, 256, MaxSize)];
        }

        /// <summary>
        /// The number of buffered bytes that have not been consumed yet.
        /// </summary>
        public int Available => end - start;

        /// <summary>
        /// The buffered bytes that have not been consumed yet.
        /// </summary>
        public ReadOnlyMemory<byte> Memory => new(buffer, start, end - start);

        /// <summary>
        /// Whether the peer closed the stream.
        /// </summary>
        public bool IsEndOfStream => endOfStream;

        /// <summary>
        /// Consumes <paramref name="count"/> buffered bytes.
        /// </summary>
        public void Advance(int count)
        {
            if (count < 0 || count > Available)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            start += count;
            if (start == end)
            {
                start = 0;
                end = 0;
            }
        }

        /// <summary>
        /// Reads more data from the connection, appending it to the buffered data.
        /// Returns false when the peer closed the stream.
        /// </summary>
        public async ValueTask<bool> ReadMoreAsync(CancellationToken cancellationToken)
        {
            if (endOfStream)
            {
                return false;
            }

            EnsureSpace();

            int read = await lease.ReadAsync(buffer.AsMemory(end, buffer.Length - end), readTimeout, cancellationToken)
                .ConfigureAwait(false);

            if (read == 0)
            {
                endOfStream = true;
                return false;
            }

            end += read;
            return true;
        }

        /// <summary>
        /// Ensures that at least one byte is buffered.
        /// Returns false when the peer closed the stream and nothing is left.
        /// </summary>
        public async ValueTask<bool> EnsureDataAsync(CancellationToken cancellationToken)
        {
            if (Available > 0)
            {
                return true;
            }

            return await ReadMoreAsync(cancellationToken).ConfigureAwait(false);
        }

        private void EnsureSpace()
        {
            if (end < buffer.Length)
            {
                return;
            }

            if (start > 0)
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                end -= start;
                start = 0;
                return;
            }

            if (buffer.Length >= MaxSize)
            {
                throw new InvalidOperationException(
                    $"The response could not be parsed: {MaxSize} bytes of unconsumed data are buffered.");
            }

            Array.Resize(ref buffer, Math.Min(MaxSize, buffer.Length * 2));
        }
    }
}
