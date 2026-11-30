using System.Text;
using MVNet.Transport;
using Xunit;

namespace MVNet.Test.Transport
{
    /// <summary>
    /// <see cref="TransportReadBuffer"/> gives the HTTP/1.1 parser its "look, consume a prefix, ask for more"
    /// contract. Exact consumption accounting is what decides whether a connection may be reused.
    /// </summary>
    public sealed class TransportReadBufferTests
    {
        private static async Task<(TransportReadBuffer Buffer, TestStream Stream, TransportConnection Transport, TransportLease Lease)>
            CreateAsync(int initialSize = 256, TimeSpan readTimeout = default)
        {
            var stream = new TestStream();
            var transport = new TransportConnection(stream);
            var lease = await transport.AcquireReadAsync(default);

            return (new TransportReadBuffer(lease, initialSize, readTimeout), stream, transport, lease);
        }

        [Fact]
        public async Task ReadMore_AppendsData_AndAdvanceConsumesAPrefix()
        {
            var (buffer, stream, transport, lease) = await CreateAsync();
            using (transport) using (lease)
            {
                stream.Feed("hello world");

                Assert.True(await buffer.ReadMoreAsync(default));
                Assert.Equal(11, buffer.Available);
                Assert.Equal("hello world", Encoding.ASCII.GetString(buffer.Memory.Span));

                buffer.Advance(6);

                Assert.Equal(5, buffer.Available);
                Assert.Equal("world", Encoding.ASCII.GetString(buffer.Memory.Span));
            }
        }

        [Fact]
        public async Task Advance_BeyondTheAvailableBytes_Throws()
        {
            var (buffer, stream, transport, lease) = await CreateAsync();
            using (transport) using (lease)
            {
                stream.Feed("abc");
                await buffer.ReadMoreAsync(default);

                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Advance(4));
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Advance(-1));
            }
        }

        [Fact]
        public async Task ReadMore_ReturnsFalseAtEndOfStream_AndStaysFalse()
        {
            var (buffer, stream, transport, lease) = await CreateAsync();
            using (transport) using (lease)
            {
                stream.Feed("x");
                stream.CompleteInbound();

                Assert.True(await buffer.ReadMoreAsync(default));
                Assert.True(!buffer.IsEndOfStream);

                Assert.True(!await buffer.ReadMoreAsync(default));
                Assert.True(buffer.IsEndOfStream);
                Assert.True(!await buffer.ReadMoreAsync(default));

                Assert.Equal(1, buffer.Available);
            }
        }

        [Fact]
        public async Task EnsureData_UsesBufferedBytesWithoutReading()
        {
            var (buffer, stream, transport, lease) = await CreateAsync();
            using (transport) using (lease)
            {
                stream.Feed("ab");
                stream.CompleteInbound();
                await buffer.ReadMoreAsync(default);

                Assert.True(await buffer.EnsureDataAsync(default));

                buffer.Advance(2);

                Assert.True(!await buffer.EnsureDataAsync(default), "nothing is buffered and the peer closed");
            }
        }

        [Fact]
        public async Task Buffer_GrowsToHoldLargeUnconsumedData()
        {
            var (buffer, stream, transport, lease) = await CreateAsync(initialSize: 256);
            using (transport) using (lease)
            {
                var data = new byte[20 * 1024];
                new Random(1).NextBytes(data);
                stream.Feed(data);

                while (buffer.Available < data.Length)
                {
                    Assert.True(await buffer.ReadMoreAsync(default));
                }

                Assert.Equal(data, buffer.Memory.ToArray());
            }
        }

        [Fact]
        public async Task Buffer_RefusesToGrowBeyondItsMaximum()
        {
            var (buffer, stream, transport, lease) = await CreateAsync(initialSize: 4096);
            using (transport) using (lease)
            {
                stream.Feed(new byte[1024 * 1024 + 4096]);

                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    while (true)
                    {
                        await buffer.ReadMoreAsync(default);
                    }
                });
            }
        }

        [Fact]
        public async Task Compaction_KeepsTheUnconsumedBytesInOrder()
        {
            var (buffer, stream, transport, lease) = await CreateAsync(initialSize: 256);
            using (transport) using (lease)
            {
                var first = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
                stream.Feed(first);
                await buffer.ReadMoreAsync(default);

                buffer.Advance(150);

                var second = Enumerable.Range(0, 200).Select(i => (byte)(i + 1)).ToArray();
                stream.Feed(second);

                while (buffer.Available < 50 + second.Length)
                {
                    await buffer.ReadMoreAsync(default);
                }

                Assert.Equal(first.Skip(150).Concat(second).ToArray(), buffer.Memory.ToArray());
            }
        }

        [Fact]
        public async Task ReadTimeout_AppliesToEveryRead_AndFaultsTheTransport()
        {
            var (buffer, _, transport, lease) = await CreateAsync(readTimeout: TimeSpan.FromMilliseconds(100));
            using (transport) using (lease)
            {
                await Assert.ThrowsAsync<TimeoutException>(async () => await buffer.ReadMoreAsync(default));

                Assert.True(transport.IsFaulted);
            }
        }

        [Fact]
        public async Task Constructor_RejectsALeaseThatCannotRead()
        {
            using var transport = new TransportConnection(new TestStream());
            using var writeLease = await transport.AcquireWriteAsync(default);

            Assert.Throws<ArgumentException>(() => new TransportReadBuffer(writeLease));
            Assert.Throws<ArgumentNullException>(() => new TransportReadBuffer(null!));
        }
    }
}
