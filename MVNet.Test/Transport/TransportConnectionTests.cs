using Xunit;

namespace MVNet.Test.Transport
{
    /// <summary>
    /// The transport layer is the foundation of the project: <c>SslStream</c> forbids two pending reads and two
    /// pending writes, and HTTP/2 multiplexes dozens of requests over one stream. These tests prove the gates, the
    /// lease lifetime and the timeout/cancellation semantics that everything above relies on.
    /// </summary>
    public sealed class TransportConnectionTests
    {
        private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(150);

        private static async Task AssertStaysPendingAsync(Task task, string message)
        {
            var finished = await Task.WhenAny(task, Task.Delay(Short));
            Assert.True(!ReferenceEquals(finished, task), message);
        }

        [Fact]
        public async Task ReadLease_IsExclusive_AWaiterGetsItOnlyAfterTheHolderReleases()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            var first = await transport.AcquireReadAsync(default);

            var second = transport.AcquireReadAsync(default);
            await AssertStaysPendingAsync(second, "a second reader must wait while the first holds the read lease");

            first.Dispose();
            using var granted = await second.WithinAsync("the waiting reader was never granted the lease");

            Assert.True(granted.CanRead);
            Assert.True(!granted.CanWrite);
        }

        [Fact]
        public async Task WriteLease_IsExclusive_AWaiterGetsItOnlyAfterTheHolderReleases()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            var first = await transport.AcquireWriteAsync(default);

            var second = transport.AcquireWriteAsync(default);
            await AssertStaysPendingAsync(second, "a second writer must wait while the first holds the write lease");

            first.Dispose();
            using var granted = await second.WithinAsync("the waiting writer was never granted the lease");

            Assert.True(granted.CanWrite);
            Assert.True(!granted.CanRead);
        }

        [Fact]
        public async Task ReadAndWriteLeases_AreIndependent_SoTheConnectionIsFullDuplex()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());

            using var reader = await transport.AcquireReadAsync(default).WithinAsync("read lease");
            using var writer = await transport.AcquireWriteAsync(default).WithinAsync(
                "a pending read lease must not block the write lease (HTTP/2 reads and writes at the same time)");

            Assert.True(reader.CanRead && writer.CanWrite);
        }

        [Fact]
        public async Task ExclusiveLease_BlocksReadersAndWritersUntilReleased()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            var exclusive = await transport.AcquireExclusiveAsync(default);

            Assert.True(exclusive.CanRead && exclusive.CanWrite);

            var reader = transport.AcquireReadAsync(default);
            var writer = transport.AcquireWriteAsync(default);

            await AssertStaysPendingAsync(reader, "readers must wait for the exclusive lease");
            await AssertStaysPendingAsync(writer, "writers must wait for the exclusive lease");

            exclusive.Dispose();

            (await reader.WithinAsync("reader after exclusive")).Dispose();
            (await writer.WithinAsync("writer after exclusive")).Dispose();
        }

        [Fact]
        public async Task PendingAcquire_CancelledByItsToken_ThrowsAndDoesNotLeakTheGate()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            var holder = await transport.AcquireReadAsync(default);

            using var cts = new CancellationTokenSource(Short);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await transport.AcquireReadAsync(cts.Token));

            holder.Dispose();

            // If the cancelled waiter had consumed or leaked the gate, this acquire would hang.
            using var again = await transport.AcquireReadAsync(default)
                .WithinAsync("the read gate leaked after a cancelled acquire");
        }

        [Fact]
        public async Task ExclusiveAcquire_ThatCannotGetTheWriteGate_ReleasesTheReadGateItAlreadyTook()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            var writeHolder = await transport.AcquireWriteAsync(default);

            using var cts = new CancellationTokenSource(Short);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await transport.AcquireExclusiveAsync(cts.Token));

            // The exclusive attempt took the read gate first. After it failed, readers must still be served.
            using var reader = await transport.AcquireReadAsync(default)
                .WithinAsync("a failed exclusive acquire kept the read gate locked");

            writeHolder.Dispose();
        }

        [Fact]
        public async Task Dispose_FailsWaitersWithObjectDisposed_InsteadOfLeavingThemHanging()
        {
            var transport = new MVNet.Transport.TransportConnection(new TestStream());
            var holder = await transport.AcquireReadAsync(default);
            var waiter = transport.AcquireReadAsync(default);

            await AssertStaysPendingAsync(waiter, "the waiter must be pending before the transport is disposed");

            transport.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waiter.WithinAsync(
                "a waiter was left hanging after the transport was disposed"));

            holder.Dispose();
        }

        [Fact]
        public async Task Acquire_AfterDispose_Throws()
        {
            var transport = new MVNet.Transport.TransportConnection(new TestStream());
            transport.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.AcquireReadAsync(default));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.AcquireWriteAsync(default));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.AcquireExclusiveAsync(default));
        }

        [Fact]
        public void Dispose_CancelsTheClosedToken_DisposesTheStream_AndIsIdempotent()
        {
            var stream = new TestStream();
            var transport = new MVNet.Transport.TransportConnection(stream);

            Assert.True(!transport.IsDisposed);
            Assert.True(!transport.Closed.IsCancellationRequested);

            transport.Dispose();
            transport.Dispose();

            Assert.True(transport.IsDisposed);
            Assert.True(transport.Closed.IsCancellationRequested);
            Assert.True(stream.IsDisposed);
        }

        [Fact]
        public async Task LeaseDispose_IsIdempotent_AndNeverReleasesAGateThatAnotherHolderOwns()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());

            var first = await transport.AcquireReadAsync(default);
            first.Dispose();

            using var second = await transport.AcquireReadAsync(default);

            // A buggy double release would hand the gate to a third reader while the second still holds it.
            first.Dispose();

            var third = transport.AcquireReadAsync(default);
            await AssertStaysPendingAsync(third, "a second Dispose of a lease released the gate of the next holder");
        }

        [Fact]
        public async Task Lease_UsedAfterRelease_Throws()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            var lease = await transport.AcquireExclusiveAsync(default);
            lease.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await lease.ReadAsync(new byte[1], CancellationToken.None));
            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await lease.WriteAsync(new byte[1], CancellationToken.None));
            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await lease.FlushAsync(CancellationToken.None));
        }

        [Fact]
        public async Task Lease_RejectsTheSideItDoesNotHold()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());

            using (var readOnly = await transport.AcquireReadAsync(default))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await readOnly.WriteAsync(new byte[1], CancellationToken.None));
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await readOnly.FlushAsync(CancellationToken.None));
            }

            using (var writeOnly = await transport.AcquireWriteAsync(default))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await writeOnly.ReadAsync(new byte[1], CancellationToken.None));
            }
        }

        [Fact]
        public async Task ReadExactly_AssemblesTheBufferFromShortReads()
        {
            var stream = new TestStream { MaxBytesPerRead = 1 };
            stream.Feed("0123456789");

            using var transport = new MVNet.Transport.TransportConnection(stream);
            using var lease = await transport.AcquireReadAsync(default);

            var buffer = new byte[10];
            await lease.ReadExactlyAsync(buffer, CancellationToken.None);

            Assert.Equal("0123456789", System.Text.Encoding.ASCII.GetString(buffer));
        }

        [Fact]
        public async Task ReadExactly_WhenThePeerClosesEarly_ThrowsEndOfStream()
        {
            var stream = new TestStream();
            stream.Feed("abc");
            stream.CompleteInbound();

            using var transport = new MVNet.Transport.TransportConnection(stream);
            using var lease = await transport.AcquireReadAsync(default);

            await Assert.ThrowsAsync<EndOfStreamException>(
                async () => await lease.ReadExactlyAsync(new byte[10], CancellationToken.None));
        }

        [Fact]
        public async Task Read_InactivityTimeout_ThrowsTimeoutException_AndMarksTheTransportFaulted()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            using var lease = await transport.AcquireReadAsync(default);

            Assert.True(!transport.IsFaulted);

            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await lease.ReadAsync(new byte[4], TimeSpan.FromMilliseconds(100), CancellationToken.None));

            Assert.True(transport.IsFaulted,
                "after a timed out read the byte stream is in an unknown state, so it must never be reused");
        }

        [Fact]
        public async Task Read_CallerCancellation_IsNotReportedAsATimeout_AndDoesNotFaultTheTransport()
        {
            using var transport = new MVNet.Transport.TransportConnection(new TestStream());
            using var lease = await transport.AcquireReadAsync(default);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await lease.ReadAsync(new byte[4], TimeSpan.FromSeconds(30), cts.Token));

            Assert.True(!transport.IsFaulted, "a caller cancellation is not a transport fault");
        }

        [Fact]
        public async Task Write_Timeout_ThrowsTimeoutException_AndMarksTheTransportFaulted()
        {
            var stream = new TestStream { WriteDelay = TimeSpan.FromSeconds(20) };
            using var transport = new MVNet.Transport.TransportConnection(stream);
            using var lease = await transport.AcquireWriteAsync(default);

            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await lease.WriteAsync(new byte[] { 1, 2, 3 }, TimeSpan.FromMilliseconds(100), CancellationToken.None));

            Assert.True(transport.IsFaulted);
        }

        [Fact]
        public async Task ReadExactly_TimeoutIsAnInactivityTimeout_NotADeadlineForTheWholeRead()
        {
            var stream = new TestStream { MaxBytesPerRead = 1 };
            using var transport = new MVNet.Transport.TransportConnection(stream);
            using var lease = await transport.AcquireReadAsync(default);

            // Five bytes arrive 80 ms apart: 400 ms in total, far beyond the 250 ms timeout, but the peer never
            // stays silent for 250 ms, so the read must succeed (this is what lets a slow download finish).
            var feeder = Task.Run(async () =>
            {
                foreach (var b in "hello"u8.ToArray())
                {
                    await Task.Delay(80);
                    stream.Feed(b);
                }
            });

            var buffer = new byte[5];
            await lease.ReadExactlyAsync(buffer, TimeSpan.FromMilliseconds(250), CancellationToken.None);
            await feeder;

            Assert.Equal("hello", System.Text.Encoding.ASCII.GetString(buffer));
            Assert.True(!transport.IsFaulted);
        }

        [Fact]
        public async Task Read_WithAnInfiniteTimeout_WaitsForTheData()
        {
            var stream = new TestStream();
            using var transport = new MVNet.Transport.TransportConnection(stream);
            using var lease = await transport.AcquireReadAsync(default);

            var read = lease.ReadAsync(new byte[3], Timeout.InfiniteTimeSpan, CancellationToken.None).AsTask();
            await AssertStaysPendingAsync(read, "the read finished without any data");

            stream.Feed("xyz");

            Assert.Equal(3, await read.WithinAsync("the read never saw the data"));
        }

        [Fact]
        public async Task Write_DeliversTheBytes_AndFlushReachesTheStream()
        {
            var stream = new TestStream();
            using var transport = new MVNet.Transport.TransportConnection(stream);
            using var lease = await transport.AcquireWriteAsync(default);

            await lease.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
            await lease.WriteAsync(new byte[] { 4, 5 }, TimeSpan.FromSeconds(5), CancellationToken.None);
            await lease.FlushAsync(CancellationToken.None);

            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, stream.Written.ToArray());
            Assert.Equal(1, stream.FlushCount);
        }

        [Fact]
        public async Task ManyConcurrentReaders_ThroughLeases_NeverOverlapOnTheStream()
        {
            var stream = new TestStream { ReadDelay = TimeSpan.FromMilliseconds(2) };
            stream.Feed(new byte[400]);
            using var transport = new MVNet.Transport.TransportConnection(stream);

            var readers = Enumerable.Range(0, 40).Select(async _ =>
            {
                using var lease = await transport.AcquireReadAsync(default);
                return await lease.ReadAsync(new byte[10], CancellationToken.None);
            }).ToArray();

            var counts = await Task.WhenAll(readers).WithinAsync("readers deadlocked");

            Assert.Equal(400, counts.Sum());
            Assert.Equal(0, stream.OverlapViolations);
            Assert.Equal(1, stream.MaxActiveReads);
        }
    }
}
