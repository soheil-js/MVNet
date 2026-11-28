using System.Net;
using System.Text;
using MVNet.Protocols.Http1;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// HTTP/1.1 tests driven by the fault knobs of <see cref="Http1TestServer"/>: malformed responses, partial TCP
    /// writes, stalls, informational responses, 204/304 responses with a misleading Content-Length, chunked bodies
    /// with trailers, malformed chunk framing and the connection reuse rules that follow from all of it.
    /// </summary>
    public sealed class Http1FaultTests
    {
        private const string ChunkedPrefix = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n";

        [Fact]
        public async Task PartialTcpWrites_AreReassembledIntoOneResponse()
        {
            await using var server = new Http1TestServer
            {
                WriteChunkSize = 7,
                WriteChunkDelay = TimeSpan.FromMilliseconds(1)
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/bytes/512")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(512, body.Length, "body length");
            TestAssert.True(body.All(c => c == 'x'), "the body was corrupted by the partial writes");
        }

        [Fact]
        public async Task MalformedStatusLine_FailsTheRequestAndTheClientRecovers()
        {
            await using var server = new Http1TestServer { ForcedRawResponse = "THIS IS NOT HTTP\r\n\r\n" };
            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<FormatException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11));

            // The broken connection must not poison the client: the next request opens a new one.
            server.ForcedRawResponse = null;

            var (status, _) = await client.GetAsync(server.Url("/bytes/5"), HttpVersion.Version11);
            TestAssert.Equal(200, status, "the client is unusable after a malformed response");
        }

        [Fact]
        public async Task StalledResponse_IsInterruptedByCancellation()
        {
            await using var server = new Http1TestServer { StallBeforeResponse = true };
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/bytes/5"), HttpVersion.Version11, cancellation.Token));
        }

        [Fact]
        public async Task TruncatedBody_IsInterruptedByCancellation()
        {
            // The headers announce 100 bytes, 10 of them arrive, and then the server goes quiet.
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n0123456789"
            };

            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            // keep-alive, so the server does not close the socket: the body read really has to wait, and only the
            // cancellation token can end it.
            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11, cancellation.Token,
                    connection: "keep-alive"));
        }

        [Fact]
        public async Task TruncatedBodyOnAClosedConnection_IsAProtocolError()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\n0123456789"
            };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<Http1ProtocolException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11, connection: "close"));
        }

        [Fact]
        public async Task ChunkedResponseWithTrailers_DeliversTheBody()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = ChunkedPrefix +
                                    "7\r\npayload\r\n0\r\nX-Trace: 1\r\nX-Checksum: 2\r\n\r\n"
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal("payload", body, "the chunk framing leaked into the body");

            // The trailers are read past the end of the body, so the exchange has to stay consistent.
            server.ForcedRawResponse = null;

            var (secondStatus, secondBody) = await client.SendAndReadAsync(new Uri(server.Url("/bytes/4")),
                HttpVersion.Version11);

            TestAssert.Equal(200, secondStatus, "status code of the follow-up request");
            TestAssert.Equal(4, secondBody.Length, "the connection was left in an inconsistent state");
        }

        [Fact]
        public async Task ChunkedResponseWithTrailers_KeepsTheConnectionReusable()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = ChunkedPrefix + "7\r\npayload\r\n0\r\nX-Trace: 1\r\n\r\n"
            };

            using var client = new FetchClient();

            for (int i = 0; i < 3; i++)
            {
                var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11,
                    connection: "keep-alive");

                TestAssert.Equal(200, status, "status code");
                TestAssert.Equal("payload", body, "body");
            }

            TestAssert.Equal(1, server.AcceptedConnections,
                "the connection was not reused after a chunked response with trailers");
        }

        [Fact]
        public async Task ChunkedResponseWithoutContentHeaders_IsStillReadAsABody()
        {
            // No Content-Type etc.: the only framing information is Transfer-Encoding, and it is enough.
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = ChunkedPrefix + "5\r\nhello\r\n0\r\n\r\n"
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal("hello", body, "the chunked body was not read");

            var (secondStatus, _) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            TestAssert.Equal(200, secondStatus, "status code of the second request");
            TestAssert.Equal(1, server.AcceptedConnections,
                "the connection was reused while the body was still on the wire");
        }

        [Fact]
        public async Task ChunkedResponseWithAContentLengthHeader_IsFramedByTransferEncoding()
        {
            // Both framing headers at once: the chunked framing has to win, and the value of Content-Length must not
            // survive as the length of the content the caller can read.
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Length: 100\r\n\r\n" +
                                    "5\r\nhello\r\n0\r\n\r\n"
            };

            using var client = new FetchClient();

            using (var request = ClientExtensions.Request(new Uri(server.Url("/")), HttpVersion.Version11,
                       connection: "keep-alive"))
            using (var response = await client.SendAsync(request))
            {
                TestAssert.Equal(200, (int)response.StatusCode, "status code");
                TestAssert.Equal("hello", await response.Content.ReadAsStringAsync(),
                    "the body has to be framed by Transfer-Encoding, not by Content-Length");
                TestAssert.Equal(5, response.Content.Headers.ContentLength,
                    "the announced Content-Length contradicts the chunked framing");
            }

            var (secondStatus, _) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            TestAssert.Equal(200, secondStatus, "status code of the second request");
            TestAssert.Equal(1, server.AcceptedConnections, "the connection must stay reusable");
        }

        [Fact]
        public async Task ChunkedBodyWithManyChunks_IsDecodedIteratively()
        {
            // 5000 chunks: a decoder that recurses once per chunk grows the stack with the size of the body.
            var raw = new StringBuilder(5000 * 8 + 64);
            raw.Append(ChunkedPrefix);

            for (int i = 0; i < 5000; i++)
            {
                raw.Append("1\r\na\r\n");
            }

            raw.Append("0\r\n\r\n");

            await using var server = new Http1TestServer { ForcedRawResponse = raw.ToString() };
            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(5000, body.Length, "body length");
            TestAssert.True(body.All(c => c == 'a'), "body content");
        }

        [Theory]
        [InlineData("zz\r\nhello\r\n0\r\n\r\n")] // not hexadecimal
        [InlineData("FFFFFFFFFFFFFFFF\r\n")]     // far beyond any representable size
        [InlineData("\r\n")]                     // no size at all
        public async Task ChunkedBodyWithAnInvalidSize_IsAProtocolError(string chunkedBody)
        {
            await using var server = new Http1TestServer { ForcedRawResponse = ChunkedPrefix + chunkedBody };
            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<Http1ProtocolException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11));
        }

        [Fact]
        public async Task ChunkedBodyWithMissingCrlfAfterTheData_IsAProtocolError()
        {
            // "hello" is announced as five bytes, but the next two bytes are not the CRLF that must follow them.
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = ChunkedPrefix + "5\r\nhelloXX0\r\n\r\n"
            };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<Http1ProtocolException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11));
        }

        [Fact]
        public async Task ChunkedTrailerWithoutAName_IsAProtocolError()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = ChunkedPrefix + "0\r\nnot-a-trailer\r\n\r\n"
            };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<Http1ProtocolException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11));
        }

        [Fact]
        public async Task ChunkedBodyThatEndsEarly_IsAProtocolError()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = ChunkedPrefix + "5\r\nhello\r\n"
            };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<Http1ProtocolException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11, connection: "close"));
        }

        [Fact]
        public async Task InformationalResponse_EarlyHints_IsSkipped()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 103 Early Hints\r\nLink: </style.css>; rel=preload\r\n\r\n" +
                                    "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nhi"
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "the informational response was not skipped");
            TestAssert.Equal("hi", body, "body of the final response");
        }

        [Fact]
        public async Task InformationalResponse_Continue_IsSkipped()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 100 Continue\r\n\r\n" +
                                    "HTTP/1.1 201 Created\r\nContent-Length: 5\r\n\r\nhello"
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11);

            TestAssert.Equal(201, status, "the 100 Continue response was not skipped");
            TestAssert.Equal("hello", body, "body of the final response");
        }

        [Fact]
        public async Task NotModifiedWithContentLength_DoesNotReadABody()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 304 Not Modified\r\nContent-Length: 1234\r\nETag: \"abc\"\r\n\r\n"
            };

            // Auto redirect is disabled because FetchClient currently treats any 3xx as a redirect, including 304,
            // which is a separate defect from the body framing this test covers.
            using var client = new FetchClient { AllowAutoRedirect = false };
            using var request = ClientExtensions.Request(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            var send = client.SendAsync(request);

            await TestAssert.CompletesWithin(send, TimeSpan.FromSeconds(2),
                "the client waited for a body that a 304 response never has");

            using var response = await send;
            TestAssert.Equal(304, (int)response.StatusCode, "status code");
            TestAssert.Equal(0, (await response.Content.ReadAsStringAsync()).Length,
                "a 304 response must not carry a body");
        }

        [Fact]
        public async Task NoContentWithContentLength_DoesNotReadABody()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 204 No Content\r\nContent-Length: 5\r\n\r\n"
            };

            using var client = new FetchClient();
            using var request = ClientExtensions.Request(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            var send = client.SendAsync(request);

            await TestAssert.CompletesWithin(send, TimeSpan.FromSeconds(2),
                "the client waited for a body that a 204 response never has");

            using var response = await send;
            TestAssert.Equal(204, (int)response.StatusCode, "status code");
        }

        [Fact]
        public async Task HeadResponse_NeverHasABody()
        {
            await using var server = new Http1TestServer { BodySize = 1234 };
            using var client = new FetchClient();

            for (int i = 0; i < 3; i++)
            {
                using var request = ClientExtensions.Request(new Uri(server.Url("/bytes/1234")),
                    HttpVersion.Version11, connection: "keep-alive");

                request.Method = HttpMethod.Head;

                using var response = await client.SendAsync(request);

                TestAssert.Equal(200, (int)response.StatusCode, "status code");
                TestAssert.Equal(0, (await response.Content.ReadAsStringAsync()).Length,
                    "a HEAD response must not carry a body");
            }

            TestAssert.Equal(1, server.AcceptedConnections, "the connection must stay reusable after a HEAD response");
        }

        [Fact]
        public async Task SuccessfulConnect_IsATunnelWithoutABody()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 Connection established\r\n\r\n"
            };

            using var client = new FetchClient();

            for (int i = 0; i < 2; i++)
            {
                using var request = ClientExtensions.Request(new Uri(server.Url("/")), HttpVersion.Version11,
                    connection: "keep-alive");

                request.Method = HttpMethod.Connect;

                using var response = await client.SendAsync(request);

                TestAssert.Equal(200, (int)response.StatusCode, "status code");
                TestAssert.Equal(0, (await response.Content.ReadAsStringAsync()).Length,
                    "a successful CONNECT response must not carry a body");
            }

            TestAssert.Equal(2, server.AcceptedConnections,
                "a tunnel must never be returned to the HTTP connection pool");
        }

        [Fact]
        public async Task BodylessResponseWithUnreadBytes_IsNotReused()
        {
            // The server breaks the protocol by sending a body with a 204. The client must not read it, and it must
            // never hand the connection back to the pool with those bytes still on the wire.
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 204 No Content\r\nContent-Length: 5\r\n\r\nhello"
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            TestAssert.Equal(204, status, "status code");
            TestAssert.Equal(0, body.Length, "a 204 response must not carry a body");

            var (secondStatus, _) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            TestAssert.Equal(204, secondStatus, "status code of the second request");
            TestAssert.Equal(2, server.AcceptedConnections,
                "a connection with unread response bytes must not be reused");
        }
    }
}
