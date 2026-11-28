namespace MVNet.Transport
{
    /// <summary>
    /// A <see cref="Stream"/> view over a <see cref="TransportConnection"/>. Every read and write acquires the
    /// matching transport gate for the duration of that single operation, so callers that still use a
    /// <see cref="Stream"/> can never produce two overlapping operations on the underlying stream.
    /// <para>
    /// Protocols should use <see cref="TransportConnection.AcquireReadAsync"/> and
    /// <see cref="TransportConnection.AcquireWriteAsync"/> instead when an operation spans several reads or
    /// writes (a frame, a header block, a response), because a per-call lock does not protect a sequence.
    /// </para>
    /// </summary>
    public sealed class CoordinatedStream : Stream
    {
        private readonly TransportConnection transport;

        public CoordinatedStream(TransportConnection transport)
        {
            ArgumentNullException.ThrowIfNull(transport);
            this.transport = transport;
        }

        /// <inheritdoc/>
        public override bool CanRead => true;

        /// <inheritdoc/>
        public override bool CanSeek => false;

        /// <inheritdoc/>
        public override bool CanWrite => true;

        /// <inheritdoc/>
        public override long Length => throw new NotSupportedException("The transport stream has no length.");

        /// <inheritdoc/>
        public override long Position
        {
            get => throw new NotSupportedException("The transport stream is not seekable.");
            set => throw new NotSupportedException("The transport stream is not seekable.");
        }

        /// <inheritdoc/>
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var lease = await transport.AcquireReadAsync(cancellationToken).ConfigureAwait(false);
            return await lease.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => await ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);

        /// <inheritdoc/>
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var lease = await transport.AcquireWriteAsync(cancellationToken).ConfigureAwait(false);
            await lease.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => await WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);

        /// <inheritdoc/>
        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            using var lease = await transport.AcquireWriteAsync(cancellationToken).ConfigureAwait(false);
            await lease.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("Synchronous I/O is not supported. Use the asynchronous overloads.");

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException("Synchronous I/O is not supported. Use the asynchronous overloads.");

        /// <inheritdoc/>
        public override void Flush()
            => throw new NotSupportedException("Synchronous I/O is not supported. Use the asynchronous overloads.");

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("The transport stream is not seekable.");

        /// <inheritdoc/>
        public override void SetLength(long value) => throw new NotSupportedException("The transport stream is not seekable.");

        /// <summary>
        /// Does nothing: the stream is owned by the <see cref="TransportConnection"/>.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
        }
    }
}
