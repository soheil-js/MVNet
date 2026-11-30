using System.Text;
using MVNet.Protocols.Http2;
using Xunit;

namespace MVNet.Test.Http2
{
    /// <summary>
    /// HPACK is the header compression of HTTP/2. A header that does not survive an encode/decode round trip, or a
    /// block from a real server that cannot be decoded, breaks every request, so both directions are checked.
    /// </summary>
    public sealed class HPackCodecTests
    {
        private static HPackCodec Codec() => new(4096, 1 << 20);

        private static List<KeyValuePair<string, string>> RoundTrip(params (string Name, string Value)[] headers)
        {
            var encoder = Codec();
            var decoder = Codec();

            var block = encoder.Encode(headers.Select(h => new Http2HeaderField(h.Name, h.Value)));

            return decoder.Decode(block);
        }

        [Fact]
        public void RequestPseudoHeaders_SurviveARoundTrip_InOrder()
        {
            var decoded = RoundTrip((":method", "GET"), (":authority", "example.test"), (":scheme", "https"),
                (":path", "/a/b?c=d"), ("user-agent", "MVNet"));

            Assert.Equal(
                new[] { ":method=GET", ":authority=example.test", ":scheme=https", ":path=/a/b?c=d", "user-agent=MVNet" },
                decoded.Select(h => $"{h.Key}={h.Value}").ToArray());
        }

        [Fact]
        public void LongValues_SurviveARoundTrip()
        {
            var longValue = new string('v', 20_000);

            var decoded = RoundTrip(("x-long", longValue), ("x-after", "ok"));

            Assert.Equal(longValue, decoded[0].Value);
            Assert.Equal("ok", decoded[1].Value);
        }

        [Fact]
        public void Utf8Values_SurviveARoundTrip()
        {
            var decoded = RoundTrip(("x-text", "caf\u00e9 \u2713 \u0633\u0644\u0627\u0645"));

            Assert.Equal("caf\u00e9 \u2713 \u0633\u0644\u0627\u0645", decoded[0].Value);
        }

        [Fact]
        public void EmptyValues_AndSensitiveHeaders_SurviveARoundTrip()
        {
            var encoder = Codec();
            var block = encoder.Encode(new[]
            {
                new Http2HeaderField("x-empty", ""),
                new Http2HeaderField("authorization", "Bearer secret", Sensitive: true)
            });

            var decoded = Codec().Decode(block);

            Assert.Equal("", decoded[0].Value);
            Assert.Equal("Bearer secret", decoded[1].Value);
        }

        [Fact]
        public void ManyHeaders_SurviveARoundTrip()
        {
            var headers = Enumerable.Range(0, 300).Select(i => ($"x-header-{i}", $"value-{i}")).ToArray();

            var decoded = RoundTrip(headers);

            Assert.Equal(300, decoded.Count);
            Assert.Equal("value-299", decoded[299].Value);
        }

        [Fact]
        public void TheSameHeaderTwice_KeepsBothOccurrences()
        {
            var decoded = RoundTrip(("set-cookie", "a=1"), ("set-cookie", "b=2"));

            Assert.Equal(new[] { "a=1", "b=2" }, decoded.Select(h => h.Value).ToArray());
        }

        [Fact]
        public void EveryBlockOfAConnection_DecodesIndependentlyOfTheEncoderState()
        {
            // The encoder uses only the static table (capacity 0), so a fresh decoder can decode any block of a
            // connection no matter which blocks it saw before.
            var encoder = Codec();
            var first = encoder.Encode(new[] { new Http2HeaderField("x-a", "1") });
            var second = encoder.Encode(new[] { new Http2HeaderField("x-a", "1") });

            Assert.Equal(first, second);
            Assert.Equal("1", Codec().Decode(second)[0].Value);
        }

        // ---- vectors of RFC 7541 ---------------------------------------------------------------------------

        [Fact]
        public void Rfc7541_C21_LiteralHeaderFieldWithIndexing_IsDecoded()
        {
            var block = new byte[]
            {
                0x40, 0x0a, 0x63, 0x75, 0x73, 0x74, 0x6f, 0x6d, 0x2d, 0x6b, 0x65, 0x79,
                0x0d, 0x63, 0x75, 0x73, 0x74, 0x6f, 0x6d, 0x2d, 0x68, 0x65, 0x61, 0x64, 0x65, 0x72
            };

            var decoded = Codec().Decode(block);

            Assert.Equal("custom-key", decoded.Single().Key);
            Assert.Equal("custom-header", decoded.Single().Value);
        }

        [Fact]
        public void Rfc7541_C24_IndexedHeaderFields_AreDecodedFromTheStaticTable()
        {
            // :method GET, :scheme http, :path /
            var decoded = Codec().Decode(new byte[] { 0x82, 0x86, 0x84 });

            Assert.Equal(
                new[] { ":method=GET", ":scheme=http", ":path=/" },
                decoded.Select(h => $"{h.Key}={h.Value}").ToArray());
        }

        [Fact]
        public void IndexedStatus200_AsSentByRealServers_IsDecoded()
        {
            var decoded = Codec().Decode(new byte[] { 0x88 }); // :status 200

            Assert.Equal(":status", decoded.Single().Key);
            Assert.Equal("200", decoded.Single().Value);
        }

        [Fact]
        public void Garbage_IsReportedAsACompressionError()
        {
            var error = Assert.Throws<Http2Exception>(() => Codec().Decode(new byte[] { 0x7f, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff }));

            Assert.Equal(Http2ErrorCode.CompressionError, error.ErrorCode);
            Assert.True(error.IsConnectionError, "a broken HPACK block desynchronizes the whole connection");
        }
    }
}
