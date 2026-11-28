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
        private byte[] buffer;
        private int start;
        private int end;
        private bool endOfStream;

        public TransportReadBuffer(TransportLease lease, int initialSize = DefaultSize)
        {
            ArgumentNullException.ThrowIfNull(lease);
            if (!lease.CanRead)
            {
                throw new ArgumentException("The lease must hold the read side of the connection.", nameof(lease));
            }

            this.lease = lease;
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

            int read = await lease.ReadAsync(buffer.AsMemory(end, buffer.Length - end), cancellationToken)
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
