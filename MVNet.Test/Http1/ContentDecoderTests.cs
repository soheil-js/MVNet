using System.IO.Compression;
using System.Text;
using Xunit;

namespace MVNet.Test.Http1
{
    public sealed class ContentDecoderTests
    {
        private static readonly byte[] Original = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Repeat("MVNet content decoding \u2713 ", 50)));

        private static byte[] Compress(Func<Stream, Stream> wrap)
        {
            var output = new MemoryStream();

            using (var compressor = wrap(output))
            {
                compressor.Write(Original);
            }

            return output.ToArray();
        }

        private static byte[] Decode(byte[] compressed, string encoding)
        {
            using var decoded = ContentDecoder.Decompress(new MemoryStream(compressed), encoding);
            var result = new MemoryStream();
            decoded.CopyTo(result);

            return result.ToArray();
        }

        [Fact]
        public void Gzip_IsDecoded()
        {
            var data = Compress(s => new GZipStream(s, CompressionLevel.Optimal));

            Assert.Equal(Original, Decode(data, "gzip"));
        }

        [Fact]
        public void Brotli_IsDecoded()
        {
            var data = Compress(s => new BrotliStream(s, CompressionLevel.Optimal));

            Assert.Equal(Original, Decode(data, "br"));
        }

        [Fact]
        public void Deflate_RawStream_IsDecoded()
        {
            var data = Compress(s => new DeflateStream(s, CompressionLevel.Optimal));

            Assert.Equal(Original, Decode(data, "deflate"));
        }

        [Theory]
        [InlineData("GZIP")]
        [InlineData("Gzip")]
        public void EncodingName_IsCaseInsensitive(string name)
        {
            var data = Compress(s => new GZipStream(s, CompressionLevel.Fastest));

            Assert.Equal(Original, Decode(data, name));
        }

        [Theory]
        [InlineData("identity")]
        [InlineData("")]
        public void IdentityAndEmptyEncoding_ReturnTheStreamUntouched(string name)
        {
            var source = new MemoryStream(Original);

            Assert.Same(source, ContentDecoder.Decompress(source, name));
        }

        [Fact]
        public void CorruptGzip_FailsInsteadOfReturningGarbage()
        {
            var data = Compress(s => new GZipStream(s, CompressionLevel.Optimal));
            data[data.Length / 2] ^= 0xFF;
            data[data.Length / 2 + 1] ^= 0xFF;

            Assert.ThrowsAny<InvalidDataException>(() => Decode(data, "gzip"));
        }
    }
}
