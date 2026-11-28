using System.Net;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// HTTP/1.1 tests driven by the fault knobs of <see cref="Http1TestServer"/>: malformed responses, partial TCP
    /// writes, stalls, informational responses, 204/304 responses with a misleading Content-Length and chunked
    /// bodies with trailers.
    /// <para>
    /// The tests marked as skipped document behaviour that the current implementation does not provide. They are
    /// written so that they fail quickly (bounded wait, explicit message) instead of hanging once they are
    /// unskipped, and the skip reason names the audit finding that has to be fixed first.
    /// </para>
    /// </summary>
    public sealed class Http1FaultTests
    {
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

        [Fact(Skip = "Known defect: a body shorter than its Content-Length is returned as if it were complete when " +
                     "the connection closes. Unskip when the body reader validates the announced length.")]
        public async Task TruncatedBodyOnAClosedConnection_IsReportedAsAnError()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\n0123456789"
            };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<Exception>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version11));
        }

        [Fact]
        public async Task ChunkedResponseWithTrailers_DeliversTheBody()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: text/plain\r\n\r\n" +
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

        [Fact(Skip = "Known defect (audit F10): a chunked response without content headers is treated as body-less " +
                     "and its connection is reused with the chunk bytes still on the wire. " +
                     "Unskip when ReceiveContentAsync decides the framing from Transfer-Encoding.")]
        public async Task ChunkedResponseWithoutContentHeaders_IsStillReadAsABody()
        {
            // No Content-Type/Content-Length at all: the only framing information is Transfer-Encoding.
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" +
                                    "5\r\nhello\r\n0\r\n\r\n"
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal("hello", body, "the chunked body was not read");
        }

        [Fact(Skip = "Known defect (audit F9): the first 1xx response is returned as the final response. " +
                     "Unskip when HttpResponseBuilder skips informational responses.")]
        public async Task InformationalResponse_IsSkipped()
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

        [Fact(Skip = "Known defect (audit F2): a 304 with Content-Length makes the client wait for a body forever. " +
                     "Unskip when 204/304/1xx are treated as body-less.")]
        public async Task NotModifiedWithContentLength_DoesNotHang()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 304 Not Modified\r\nContent-Length: 1234\r\nETag: \"abc\"\r\n\r\n"
            };

            using var client = new FetchClient();
            using var request = ClientExtensions.Request(new Uri(server.Url("/")), HttpVersion.Version11,
                connection: "keep-alive");

            var send = client.SendAsync(request);

            await TestAssert.CompletesWithin(send, TimeSpan.FromSeconds(2),
                "the client waited for a body that a 304 response never has");

            using var response = await send;
            TestAssert.Equal(304, (int)response.StatusCode, "status code");
        }

        [Fact(Skip = "Known defect (audit F2): a 204 with Content-Length makes the client wait for a body forever. " +
                     "Unskip when 204/304/1xx are treated as body-less.")]
        public async Task NoContentWithContentLength_DoesNotHang()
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

        [Fact(Skip = "Known defect (audit F23): the chunked decoder consumes only two bytes of the trailer block, " +
                     "so the connection is never reusable after trailers. Unskip when trailers are consumed fully.")]
        public async Task ChunkedResponseWithTrailers_KeepsTheConnectionReusable()
        {
            await using var server = new Http1TestServer
            {
                ForcedRawResponse = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: text/plain\r\n\r\n" +
                                    "7\r\npayload\r\n0\r\nX-Trace: 1\r\n\r\n"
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
    }
}
