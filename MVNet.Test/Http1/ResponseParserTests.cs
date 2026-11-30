using System.IO.Compression;
using System.Net;
using System.Text;
using MVNet.Protocols.Http1;
using MVNet.Transport;
using Xunit;

namespace MVNet.Test.Http1
{
    /// <summary>
    /// <see cref="HttpResponseBuilder"/> is the HTTP/1.1 response parser: framing (length, chunked, until close),
    /// interim responses, bodiless responses and the exact decision whether the connection may be reused. A wrong
    /// framing decision does not only fail one request, it corrupts the next response on the same connection.
    /// </summary>
    public sealed class ResponseParserTests
    {
        private sealed class Parsed : IDisposable
        {
            public required HttpResponse Response { get; init; }

            public required HttpResponseBuilder Builder { get; init; }

            public required TransportReadBuffer Reader { get; init; }

            public required TransportConnection Transport { get; init; }

            public required HttpRequest Request { get; init; }

            public string Body => Response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            public void Dispose()
            {
                Response.Dispose();
                Request.Dispose();
                Transport.Dispose();
            }
        }

        private static async Task<Parsed> ParseAsync(string wire, HttpMethod? method = null, bool closeAfter = false,
            int maxBytesPerRead = int.MaxValue, bool readContent = true)
            => await ParseAsync(Encoding.Latin1.GetBytes(wire), method, closeAfter, maxBytesPerRead, readContent);

        private static async Task<Parsed> ParseAsync(byte[] wire, HttpMethod? method = null, bool closeAfter = false,
            int maxBytesPerRead = int.MaxValue, bool readContent = true)
        {
            var stream = new TestStream { MaxBytesPerRead = maxBytesPerRead };
            stream.Feed(wire);

            if (closeAfter)
            {
                stream.CompleteInbound();
            }

            var transport = new TransportConnection(stream);
            var lease = await transport.AcquireReadAsync(default);
            var request = new HttpRequest("http://example.test/") { Method = method ?? HttpMethod.Get };
            var reader = new TransportReadBuffer(lease, 256, TimeSpan.FromSeconds(3));
            var builder = new HttpResponseBuilder();

            var response = await builder.GetResponseAsync(request, reader, readContent).WithinAsync(
                "the parser did not finish: it is waiting for bytes that never arrive");

            return new Parsed
            {
                Response = response,
                Builder = builder,
                Reader = reader,
                Transport = transport,
                Request = request
            };
        }

        // ---- status line and headers -------------------------------------------------------------------------

        [Theory]
        [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n", 200, 1, 1)]
        [InlineData("HTTP/1.0 404 Not Found\r\nContent-Length: 0\r\n\r\n", 404, 1, 0)]
        [InlineData("HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n", 500, 1, 1)]
        [InlineData("HTTP/1.1 599 \r\nContent-Length: 0\r\n\r\n", 599, 1, 1)]
        public async Task StatusLine_IsParsed(string wire, int status, int major, int minor)
        {
            using var parsed = await ParseAsync(wire);

            Assert.Equal(status, (int)parsed.Response.StatusCode);
            Assert.Equal(new Version(major, minor), parsed.Response.Version);
        }

        [Fact]
        public async Task StatusLine_WithoutAReasonPhrase_IsAccepted()
        {
            using var parsed = await ParseAsync("HTTP/1.1 204\r\n\r\n");

            Assert.Equal(HttpStatusCode.NoContent, parsed.Response.StatusCode);
        }

        [Fact]
        public async Task HeaderLookup_IsCaseInsensitive_AndValuesAreTrimmed()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nX-Custom-Header: spaced value\r\nServer: MVNetTest\r\nContent-Length: 0\r\n\r\n");

            Assert.Equal("spaced value", parsed.Response["x-custom-header"]);
            Assert.Equal("spaced value", parsed.Response["X-CUSTOM-HEADER"]);
            Assert.Equal("MVNetTest", parsed.Response.Headers["server"]);
        }

        [Fact]
        public async Task ContentHeaders_AreExposedOnTheContent_NotInTheResponseHeaders()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: 2\r\n\r\nhi");

            Assert.Equal("text/plain", parsed.Response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("hi", parsed.Body);
        }

        [Fact]
        public async Task SetCookie_GoesToTheRequestCookieStorage_AndEveryCookieIsKept()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nSet-Cookie: a=1; Path=/\r\nSet-Cookie: b=2; Path=/\r\nContent-Length: 0\r\n\r\n");

            Assert.True(parsed.Request.Cookies.Contains(parsed.Request.Uri, "a"));
            Assert.True(parsed.Request.Cookies.Contains(parsed.Request.Uri, "b"));
            Assert.True(!parsed.Response.Headers.ContainsKey("Set-Cookie"));
        }

        [Fact]
        public async Task Location_IsExposed()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 302 Found\r\nLocation: /next?x=1\r\nContent-Length: 0\r\n\r\n");

            Assert.Equal("/next?x=1", parsed.Response.Location);
            Assert.True(parsed.Response.HasRedirect);
        }

        [Fact]
        public async Task ResponseHeadSplitIntoTinyReads_IsReassembled()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nServer: split\r\nContent-Length: 5\r\n\r\nhello", maxBytesPerRead: 1);

            Assert.Equal("split", parsed.Response["Server"]);
            Assert.Equal("hello", parsed.Body);
        }

        // ---- body framing ------------------------------------------------------------------------------------

        [Fact]
        public async Task ContentLengthBody_IsReadExactly()
        {
            using var parsed = await ParseAsync("HTTP/1.1 200 OK\r\nContent-Length: 11\r\n\r\nhello world");

            Assert.Equal("hello world", parsed.Body);
        }

        [Fact]
        public async Task ContentLengthBody_LargerThanTheBuffer_IsReadCompletely()
        {
            var body = new string('z', 300_000);

            using var parsed = await ParseAsync($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\n\r\n{body}");

            Assert.Equal(body.Length, parsed.Body.Length);
            Assert.True(parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task UnexpectedBytesAfterTheBody_AreNotConsumed_AndTheConnectionIsNotReused()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabcHTTP/1.1 200 OK\r\n");

            Assert.Equal("abc", parsed.Body); // the body stops exactly at Content-Length
            Assert.Equal("HTTP/1.1 200 OK\r\n".Length, parsed.Reader.Available);

            // The client never pipelines, so a byte that nobody asked for means the connection is out of step with
            // the message boundaries and must not carry another request.
            Assert.True(!parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task ChunkedBody_IsDecoded()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n");

            Assert.Equal("hello world", parsed.Body);
            Assert.True(parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task ChunkedBodyWithTrailers_IsDecoded_AndTheConnectionStaysReusable()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n0\r\nX-Trailer: 1\r\n\r\n");

            Assert.Equal("abc", parsed.Body);
            Assert.Equal(0, parsed.Reader.Available);
            Assert.True(parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task ChunkedBodyDeliveredInTinyReads_IsDecoded()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n", maxBytesPerRead: 2);

            Assert.Equal("hello", parsed.Body);
        }

        [Fact]
        public async Task ChunkedEncoding_WinsOverAContentLengthHeader()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nContent-Length: 999\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nok\r\n0\r\n\r\n");

            Assert.Equal("ok", parsed.Body);
        }

        [Fact]
        public async Task BodyWithoutLength_IsReadUntilTheServerCloses_AndTheConnectionIsNotReusable()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nstreamed until close", closeAfter: true);

            Assert.Equal("streamed until close", parsed.Body);
            Assert.True(!parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task Http10Response_WithoutLength_IsReadUntilClose()
        {
            using var parsed = await ParseAsync("HTTP/1.0 200 OK\r\n\r\nold school body", closeAfter: true);

            Assert.Equal("old school body", parsed.Body);
            Assert.True(!parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task ZeroLengthBody_IsEmpty()
        {
            using var parsed = await ParseAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");

            Assert.Equal("", parsed.Body);
            Assert.True(parsed.Builder.IsConnectionReusable);
        }

        // ---- responses that never have a body ----------------------------------------------------------------

        [Fact]
        public async Task HeadResponse_HasNoBody_EvenThoughItAnnouncesALength()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n", HttpMethod.Head);

            Assert.Equal("", parsed.Body);
            Assert.Equal(0, parsed.Reader.Available);
            Assert.True(parsed.Builder.IsConnectionReusable);
        }

        [Theory]
        [InlineData("HTTP/1.1 204 No Content\r\nContent-Length: 5\r\n\r\n")]
        [InlineData("HTTP/1.1 304 Not Modified\r\nContent-Length: 5\r\n\r\n")]
        public async Task NoContentAndNotModified_NeverHaveABody(string wire)
        {
            using var parsed = await ParseAsync(wire + "NEXT");

            Assert.Equal("", parsed.Body);
            Assert.Equal(4, parsed.Reader.Available);
        }

        // ---- interim and special responses ------------------------------------------------------------------

        [Fact]
        public async Task ContinueResponse_IsSkipped()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");

            Assert.Equal(HttpStatusCode.OK, parsed.Response.StatusCode);
            Assert.Equal("ok", parsed.Body);
        }

        [Fact]
        public async Task EarlyHints_AreSkipped_AndTheirHeadersDoNotLeakIntoTheFinalResponse()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 103 Early Hints\r\nLink: </style.css>; rel=preload\r\n\r\n" +
                "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok");

            Assert.Equal(HttpStatusCode.OK, parsed.Response.StatusCode);
            Assert.True(!parsed.Response.Headers.ContainsKey("Link"));
        }

        [Fact]
        public async Task SwitchingProtocols_IsTheFinalResponse_NotAnInterimOne()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");

            Assert.Equal(HttpStatusCode.SwitchingProtocols, parsed.Response.StatusCode);
            Assert.True(!parsed.Builder.IsConnectionReusable, "after 101 the connection no longer speaks HTTP");
        }

        [Fact]
        public async Task SuccessfulConnect_IsATunnel_WithoutABody()
        {
            using var parsed = await ParseAsync(
                "HTTP/1.1 200 Connection established\r\n\r\nTUNNEL", new HttpMethod("CONNECT"));

            Assert.Equal("", parsed.Body);
            Assert.Equal(6, parsed.Reader.Available);
            Assert.True(!parsed.Builder.IsConnectionReusable);
        }

        // ---- connection reuse --------------------------------------------------------------------------------

        [Fact]
        public async Task Http11_WithoutConnectionHeader_IsPersistent()
        {
            using var parsed = await ParseAsync("HTTP/1.1 200 OK\r\nContent-Length: 1\r\n\r\nx");

            Assert.True(parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task ConnectionClose_MakesTheConnectionNonReusable()
        {
            using var parsed = await ParseAsync("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 1\r\n\r\nx");

            Assert.True(!parsed.Builder.IsConnectionReusable);
        }

        [Fact]
        public async Task Http10_WithoutKeepAlive_IsNotPersistent()
        {
            using var parsed = await ParseAsync("HTTP/1.0 200 OK\r\nContent-Length: 1\r\n\r\nx");

            Assert.True(!parsed.Builder.IsConnectionReusable);
        }

        // ---- content encoding --------------------------------------------------------------------------------

        [Fact]
        public async Task GzipBody_IsDecompressedTransparently()
        {
            var payload = new MemoryStream();

            using (var gzip = new GZipStream(payload, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes("compressed hello"));
            }

            var head = Encoding.Latin1.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: {payload.Length}\r\n\r\n");

            using var parsed = await ParseAsync(head.Concat(payload.ToArray()).ToArray());

            Assert.Equal("compressed hello", parsed.Body);
        }

        // ---- malformed and hostile input --------------------------------------------------------------------

        [Fact]
        public async Task TruncatedBody_IsAnErrorNotASilentShortRead()
        {
            await Assert.ThrowsAnyAsync<IOException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nabcd", closeAfter: true));
        }

        [Fact]
        public async Task ConnectionClosedBeforeAnyResponse_IsAnIoError()
        {
            await Assert.ThrowsAnyAsync<IOException>(async () => await ParseAsync("", closeAfter: true));
        }

        [Fact]
        public async Task GarbageStatusLine_IsRejected()
        {
            await Assert.ThrowsAnyAsync<Exception>(
                async () => await ParseAsync("this is not http\r\nContent-Length: 0\r\n\r\n", closeAfter: true));
        }

        [Fact]
        public async Task NonNumericContentLength_IsAProtocolError()
        {
            await Assert.ThrowsAsync<Http1ProtocolException>(
                async () => await ParseAsync("HTTP/1.1 200 OK\r\nContent-Length: abc\r\n\r\n"));
        }

        [Fact]
        public async Task EndlessHeaderBlock_IsRejectedInsteadOfBufferingWithoutLimit()
        {
            var flood = "HTTP/1.1 200 OK\r\n" + string.Concat(Enumerable.Repeat("X-Padding: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\r\n", 60_000));

            await Assert.ThrowsAnyAsync<Exception>(async () => await ParseAsync(flood));
        }

        [Fact]
        public async Task EndlessInterimResponses_AreRejected()
        {
            var wire = string.Concat(Enumerable.Repeat("HTTP/1.1 100 Continue\r\n\r\n", 200)) +
                       "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";

            await Assert.ThrowsAsync<Http1ProtocolException>(async () => await ParseAsync(wire));
        }
    }
}
