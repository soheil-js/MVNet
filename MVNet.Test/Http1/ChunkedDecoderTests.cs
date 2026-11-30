using System.Buffers;
using System.Text;
using MVNet.Protocols.Http1;
using Xunit;

namespace MVNet.Test.Http1
{
    /// <summary>
    /// The chunked decoder is a streaming state machine: the bytes of one chunk can arrive in any number of reads, and
    /// whatever follows the terminating chunk belongs to the next response on the connection.
    /// </summary>
    public sealed class ChunkedDecoderTests
    {
        private static (string Decoded, bool Finished, int Leftover) Run(params string[] feeds)
        {
            using var decoder = new ChunkedDecoderOptimized();
            var pending = new List<byte>();

            foreach (var feed in feeds)
            {
                pending.AddRange(Encoding.Latin1.GetBytes(feed));

                var sequence = new ReadOnlySequence<byte>(pending.ToArray());
                decoder.Decode(ref sequence);
                pending = sequence.ToArray().ToList();
            }

            var decoded = Encoding.Latin1.GetString(((MemoryStream)decoder.DecodedStream).ToArray());

            return (decoded, decoder.Finished, pending.Count);
        }

        [Fact]
        public void SingleChunk_IsDecoded()
        {
            var (decoded, finished, leftover) = Run("5\r\nhello\r\n0\r\n\r\n");

            Assert.Equal("hello", decoded);
            Assert.True(finished);
            Assert.Equal(0, leftover);
        }

        [Fact]
        public void MultipleChunks_AreConcatenated()
        {
            var (decoded, finished, _) = Run("3\r\nabc\r\n4\r\ndefg\r\n1\r\nh\r\n0\r\n\r\n");

            Assert.Equal("abcdefgh", decoded);
            Assert.True(finished);
        }

        [Theory]
        [InlineData("a\r\n0123456789\r\n0\r\n\r\n")]
        [InlineData("A\r\n0123456789\r\n0\r\n\r\n")]
        [InlineData("000a\r\n0123456789\r\n0\r\n\r\n")]
        public void ChunkSize_IsHexadecimal_InAnyCase(string wire)
        {
            var (decoded, finished, _) = Run(wire);

            Assert.Equal("0123456789", decoded);
            Assert.True(finished);
        }

        [Fact]
        public void ChunkExtensions_AreIgnored()
        {
            var (decoded, finished, _) = Run("5;name=value;other\r\nhello\r\n0\r\n\r\n");

            Assert.Equal("hello", decoded);
            Assert.True(finished);
        }

        [Fact]
        public void Trailers_AreConsumed_AndDoNotLeakIntoTheBody()
        {
            var (decoded, finished, leftover) = Run("3\r\nabc\r\n0\r\nX-Checksum: 123\r\nX-Other: 4\r\n\r\n");

            Assert.Equal("abc", decoded);
            Assert.True(finished);
            Assert.Equal(0, leftover);
        }

        [Fact]
        public void BytesAfterTheTerminatingChunk_AreLeftForTheNextResponse()
        {
            var (decoded, finished, leftover) = Run("2\r\nok\r\n0\r\n\r\nHTTP/1.1 200 OK\r\n");

            Assert.Equal("ok", decoded);
            Assert.True(finished);
            Assert.Equal("HTTP/1.1 200 OK\r\n".Length, leftover);
        }

        [Fact]
        public void DataArrivingOneByteAtATime_IsDecodedIdentically()
        {
            var wire = "5\r\nhello\r\n6;ext=1\r\n world\r\n0\r\nT: v\r\n\r\n";
            var feeds = wire.Select(c => c.ToString()).ToArray();

            var (decoded, finished, leftover) = Run(feeds);

            Assert.Equal("hello world", decoded);
            Assert.True(finished);
            Assert.Equal(0, leftover);
        }

        [Fact]
        public void ChunkSplitInTheMiddleOfItsData_IsContinuedOnTheNextRead()
        {
            var (decoded, finished, _) = Run("a\r\n01234", "56789\r\n0\r\n", "\r\n");

            Assert.Equal("0123456789", decoded);
            Assert.True(finished);
        }

        [Fact]
        public void TenThousandTinyChunks_AreDecodedIteratively()
        {
            var wire = new StringBuilder();

            for (int i = 0; i < 10_000; i++)
            {
                wire.Append("1\r\nx\r\n");
            }

            wire.Append("0\r\n\r\n");

            var (decoded, finished, _) = Run(wire.ToString());

            Assert.Equal(10_000, decoded.Length);
            Assert.True(finished);
        }

        [Fact]
        public void IncompleteInput_IsNotFinished()
        {
            var (decoded, finished, _) = Run("5\r\nhel");

            Assert.Equal("hel", decoded);
            Assert.True(!finished);
        }

        [Theory]
        [InlineData("zz\r\nxx\r\n0\r\n\r\n")]
        [InlineData("-1\r\nx\r\n0\r\n\r\n")]
        [InlineData("\r\nx\r\n0\r\n\r\n")]
        public void InvalidChunkSize_IsAProtocolError(string wire)
        {
            Assert.ThrowsAny<Http1ProtocolException>(() => Run(wire));
        }

        [Fact]
        public void ChunkSizeAboveTheLimit_IsAProtocolError()
        {
            Assert.ThrowsAny<Http1ProtocolException>(() => Run("FFFFFFFFFF\r\nx\r\n0\r\n\r\n"));
        }

        [Fact]
        public void MissingCrlfAfterTheChunkData_IsAProtocolError()
        {
            Assert.ThrowsAny<Http1ProtocolException>(() => Run("3\r\nabcXX0\r\n\r\n"));
        }

        [Fact]
        public void TrailerWithoutAName_IsAProtocolError()
        {
            Assert.ThrowsAny<Http1ProtocolException>(() => Run("0\r\n: value\r\n\r\n"));
        }
    }
}
