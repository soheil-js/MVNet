namespace MVNet.Test
{
    internal static class StreamHelpers
    {
        /// <summary>
        /// Writes <paramref name="payload"/> either in one piece or, when <paramref name="chunkSize"/> is greater
        /// than zero, in pieces of that size with a flush (and optionally a delay) between them.
        /// <para>
        /// Splitting writes is what simulates a response that is delivered in several TCP segments, which is the
        /// normal case on a real network and the only way to reproduce readers that assume a single Read returns
        /// everything that was written.
        /// </para>
        /// </summary>
        public static async Task WriteSplitAsync(this Stream stream, ReadOnlyMemory<byte> payload, int chunkSize,
            TimeSpan delay, CancellationToken cancellationToken)
        {
            if (payload.Length == 0)
            {
                return;
            }

            if (chunkSize <= 0)
            {
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            int offset = 0;

            while (offset < payload.Length)
            {
                int count = Math.Min(chunkSize, payload.Length - offset);

                await stream.WriteAsync(payload.Slice(offset, count), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

                offset += count;

                if (delay > TimeSpan.Zero && offset < payload.Length)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Waits until the connection is cancelled. Used by the stall faults: the socket stays open but no more
        /// bytes are sent, so the client's read never completes on its own.
        /// </summary>
        public static Task StallAsync(CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}
