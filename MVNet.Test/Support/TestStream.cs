namespace MVNet.Test
{
    /// <summary>
    /// An in-memory duplex stream that behaves like the streams the library runs on (<c>SslStream</c>,
    /// <c>NetworkStream</c>) in the one aspect the transport layer exists for: it is <b>not</b> safe for overlapping
    /// operations. Every time two reads (or two writes) are pending at once, <see cref="OverlapViolations"/> is
    /// incremented, so a test can prove that the coordination layer never lets that happen.
    /// </summary>
    internal sealed class TestStream : Stream
    {
        private readonly object sync = new();
        private readonly Queue<byte> inbound = new();
        private TaskCompletionSource signal = NewSignal();
        private bool endOfInbound;
        private int activeReads;
        private int activeWrites;
        private int maxActiveReads;
        private int maxActiveWrites;
        private int overlapViolations;

        public MemoryStream Written { get; } = new();

        /// <summary>Limits how many bytes one read returns (simulates short reads / TCP segmentation).</summary>
        public int MaxBytesPerRead { get; set; } = int.MaxValue;

        /// <summary>A delay inside every read, before it looks at the data (makes overlaps likely).</summary>
        public TimeSpan ReadDelay { get; set; }

        /// <summary>A delay inside every write (makes overlaps likely).</summary>
        public TimeSpan WriteDelay { get; set; }

        public bool IsDisposed { get; private set; }

        public int OverlapViolations => Volatile.Read(ref overlapViolations);

        public int MaxActiveReads => Volatile.Read(ref maxActiveReads);

        public int MaxActiveWrites => Volatile.Read(ref maxActiveWrites);

        public int FlushCount { get; private set; }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Makes bytes available to the reader.</summary>
        public void Feed(params byte[] data)
        {
            lock (sync)
            {
                foreach (var b in data)
                {
                    inbound.Enqueue(b);
                }

                var previous = signal;
                signal = NewSignal();
                previous.TrySetResult();
            }
        }

        public void Feed(string ascii) => Feed(System.Text.Encoding.Latin1.GetBytes(ascii));

        /// <summary>The peer closed its side: once the queue is empty, reads return 0.</summary>
        public void CompleteInbound()
        {
            lock (sync)
            {
                endOfInbound = true;
                var previous = signal;
                signal = NewSignal();
                previous.TrySetResult();
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int now = Interlocked.Increment(ref activeReads);

            if (now > 1)
            {
                Interlocked.Increment(ref overlapViolations);
            }

            UpdateMax(ref maxActiveReads, now);

            try
            {
                if (ReadDelay > TimeSpan.Zero)
                {
                    await Task.Delay(ReadDelay, cancellationToken).ConfigureAwait(false);
                }

                while (true)
                {
                    Task wait;

                    lock (sync)
                    {
                        if (inbound.Count > 0)
                        {
                            int count = Math.Min(Math.Min(buffer.Length, inbound.Count), MaxBytesPerRead);

                            for (int i = 0; i < count; i++)
                            {
                                buffer.Span[i] = inbound.Dequeue();
                            }

                            return count;
                        }

                        if (endOfInbound || IsDisposed)
                        {
                            return 0;
                        }

                        wait = signal.Task;
                    }

                    await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeReads);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int now = Interlocked.Increment(ref activeWrites);

            if (now > 1)
            {
                Interlocked.Increment(ref overlapViolations);
            }

            UpdateMax(ref maxActiveWrites, now);

            try
            {
                if (WriteDelay > TimeSpan.Zero)
                {
                    await Task.Delay(WriteDelay, cancellationToken).ConfigureAwait(false);
                }

                lock (Written)
                {
                    Written.Write(buffer.Span);
                }
            }
            finally
            {
                Interlocked.Decrement(ref activeWrites);
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushCount++;
            return Task.CompletedTask;
        }

        private static void UpdateMax(ref int target, int value)
        {
            while (true)
            {
                int observed = Volatile.Read(ref target);

                if (value <= observed || Interlocked.CompareExchange(ref target, value, observed) == observed)
                {
                    return;
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;

            lock (sync)
            {
                var previous = signal;
                signal = NewSignal();
                previous.TrySetResult();
            }

            base.Dispose(disposing);
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
