using MVNet.Transport;
using Xunit;

namespace MVNet.Test.Transport
{
    /// <summary>
    /// <see cref="CoordinatedStream"/> is the project's custom <see cref="Stream"/>: a view over the transport whose
    /// every operation takes the matching gate, so legacy <see cref="Stream"/> users can never create the overlapping
    /// operations that <c>SslStream</c> rejects.
    /// </summary>
    public sealed class CoordinatedStreamTests
    {
        [Fact]
        public async Task ConcurrentReads_NeverOverlapOnTheUnderlyingStream()
        {
            var inner = new TestStream { ReadDelay = TimeSpan.FromMilliseconds(3) };
            inner.Feed(new byte[500]);

            using var transport = new TransportConnection(inner);
            var stream = new CoordinatedStream(transport);

            var reads = Enumerable.Range(0, 50)
                .Select(_ => stream.ReadAsync(new byte[10], CancellationToken.None).AsTask())
                .ToArray();

            var counts = await Task.WhenAll(reads).WithinAsync("concurrent reads deadlocked");

            Assert.Equal(500, counts.Sum());
            Assert.Equal(0, inner.OverlapViolations);
            Assert.Equal(1, inner.MaxActiveReads);
        }

        [Fact]
        public async Task ConcurrentWrites_NeverOverlap_AndEveryWriteStaysContiguous()
        {
            var inner = new TestStream { WriteDelay = TimeSpan.FromMilliseconds(3) };
            using var transport = new TransportConnection(inner);
            var stream = new CoordinatedStream(transport);

            var writes = Enumerable.Range(0, 20).Select(i =>
            {
                var payload = new byte[50];
                Array.Fill(payload, (byte)i);

                return stream.WriteAsync(payload, CancellationToken.None).AsTask();
            }).ToArray();

            await Task.WhenAll(writes).WithinAsync("concurrent writes deadlocked");

            var all = inner.Written.ToArray();

            Assert.Equal(1000, all.Length);
            Assert.Equal(0, inner.OverlapViolations);

            // Every 50 byte write must be one uninterrupted run: interleaving would mix values inside a block.
            for (int block = 0; block < 20; block++)
            {
                byte expected = all[block * 50];
                Assert.True(all.Skip(block * 50).Take(50).All(b => b == expected),
                    $"block {block} was interleaved with another write");
            }

            Assert.Equal(Enumerable.Range(0, 20).Select(i => (byte)i).OrderBy(b => b),
                Enumerable.Range(0, 20).Select(b => all[b * 50]).OrderBy(b => b));
        }

        [Fact]
        public async Task APendingRead_DoesNotBlockAWrite()
        {
            var inner = new TestStream();
            using var transport = new TransportConnection(inner);
            var stream = new CoordinatedStream(transport);

            var pendingRead = stream.ReadAsync(new byte[4], CancellationToken.None).AsTask();

            // The read has nothing to read, yet the write side must stay available (full duplex).
            await stream.WriteAsync(new byte[] { 9, 9 }, CancellationToken.None)
                .AsTask().WithinAsync("a pending read blocked a write");
            await stream.FlushAsync(CancellationToken.None).WithinAsync("a pending read blocked a flush");

            Assert.Equal(new byte[] { 9, 9 }, inner.Written.ToArray());
            Assert.True(!pendingRead.IsCompleted);

            inner.Feed(1, 2, 3, 4);
            Assert.Equal(4, await pendingRead.WithinAsync("the pending read never completed"));
        }

        [Fact]
        public async Task ReadWaitingForTheGate_IsCancelledByItsToken()
        {
            using var transport = new TransportConnection(new TestStream());
            using var holder = await transport.AcquireReadAsync(default);
            var stream = new CoordinatedStream(transport);

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await stream.ReadAsync(new byte[1], cts.Token));
        }

        [Fact]
        public async Task LeaseHolder_ExcludesTheStreamView_UntilReleased()
        {
            var inner = new TestStream();
            inner.Feed(7);
            using var transport = new TransportConnection(inner);
            var stream = new CoordinatedStream(transport);

            var lease = await transport.AcquireReadAsync(default);
            var viewRead = stream.ReadAsync(new byte[1], CancellationToken.None).AsTask();

            await Task.Delay(100);
            Assert.True(!viewRead.IsCompleted, "the stream view read while a lease held the read side");

            lease.Dispose();
            Assert.Equal(1, await viewRead.WithinAsync("the stream view never got the read side"));
        }

        [Fact]
        public void SynchronousIo_IsNotSupported_ToProtectTheGates()
        {
            using var transport = new TransportConnection(new TestStream());
            var stream = new CoordinatedStream(transport);

            Assert.True(stream.CanRead);
            Assert.True(stream.CanWrite);
            Assert.True(!stream.CanSeek);

            Assert.Throws<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
            Assert.Throws<NotSupportedException>(() => stream.Write(new byte[1], 0, 1));
            Assert.Throws<NotSupportedException>(() => stream.Flush());
            Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => stream.SetLength(1));
            Assert.Throws<NotSupportedException>(() => _ = stream.Length);
            Assert.Throws<NotSupportedException>(() => _ = stream.Position);
        }

        [Fact]
        public async Task ArrayOverloads_BehaveLikeTheMemoryOverloads()
        {
            var inner = new TestStream();
            inner.Feed("abcdef");
            using var transport = new TransportConnection(inner);
            var stream = new CoordinatedStream(transport);

            var buffer = new byte[10];
            int read = await stream.ReadAsync(buffer, 2, 4, CancellationToken.None);

            Assert.Equal(4, read);
            Assert.Equal("abcd", System.Text.Encoding.ASCII.GetString(buffer, 2, 4));

            await stream.WriteAsync(new byte[] { 1, 2, 3, 4, 5 }, 1, 3, CancellationToken.None);
            Assert.Equal(new byte[] { 2, 3, 4 }, inner.Written.ToArray());
        }

        [Fact]
        public async Task DisposingTheStreamView_DoesNotCloseTheTransport()
        {
            var inner = new TestStream();
            using var transport = new TransportConnection(inner);
            var stream = new CoordinatedStream(transport);

            stream.Dispose();

            Assert.True(!transport.IsDisposed, "the transport owns the connection, not the view");
            Assert.True(!inner.IsDisposed);

            using var lease = await transport.AcquireWriteAsync(default);
        }
    }
}
