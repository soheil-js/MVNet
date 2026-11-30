using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MVNet.Protocols.Http1;
using Xunit;

namespace MVNet.Test.Http1
{
    /// <summary>
    /// End-to-end HTTP/1.1 over real sockets against a server that records every byte-level detail of what the client
    /// sent: request serialization, bodies, framing of responses, connection reuse, redirects, cookies and the retry
    /// behavior after a broken connection.
    /// </summary>
    public sealed class Http1ClientTests
    {
        private static HttpRequest NewRequest(string url, HttpMethod? method = null, HttpContent? content = null,
            string? connection = null)
        {
            var request = new HttpRequest(url)
            {
                Version = HttpVersion.Version11,
                Method = method ?? (content == null ? HttpMethod.Get : HttpMethod.Post),
                Content = content
            };

            if (connection != null)
            {
                request.AddHeader("Connection", connection);
            }

            return request;
        }

        private static async Task<(HttpResponse Response, string Body)> SendAsync(FetchClient client, HttpRequest request)
        {
            var response = await client.SendAsync(request).WithinAsync("the request did not complete");
            var body = await response.Content.ReadAsStringAsync();

            return (response, body);
        }

        // ---- request serialization --------------------------------------------------------------------------

        [Fact]
        public async Task Get_PutsTheExpectedBytesOnTheWire()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/path/to?x=1&y=a%20b"));
            request.AddHeader("User-Agent", "MVNet-Health");
            request.AddHeader("Accept", "text/plain");

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("GET /path/to?x=1&y=a%20b", body);
            }

            var seen = server.Single();

            Assert.Equal("GET", seen.Method);
            Assert.Equal("/path/to?x=1&y=a%20b", seen.Target);
            Assert.Equal("HTTP/1.1", seen.Version);
            Assert.Equal($"127.0.0.1:{server.Port}", seen.Header("Host"));
            Assert.Equal("MVNet-Health", seen.Header("User-Agent"));
            Assert.Equal("text/plain", seen.Header("Accept"));
            Assert.Equal("Close", seen.Header("Connection"));
            Assert.Equal(0, seen.Body.Length);
            Assert.Equal(1, seen.HeaderCount("Host"));
        }

        [Fact]
        public async Task CustomHeaders_ArriveWithTheirNamesCaseAndValues()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());
            request.AddHeader("X-Mixed-Case", "Value With Spaces");
            request.AddHeader("X-Unicode-Free", "a=b; c=d");

            (await SendAsync(client, request)).Response.Dispose();

            var seen = server.Single();

            Assert.Contains(seen.Headers, h => h.Key == "X-Mixed-Case" && h.Value == "Value With Spaces");
            Assert.Contains(seen.Headers, h => h.Key == "X-Unicode-Free" && h.Value == "a=b; c=d");
        }

        [Fact]
        public async Task Post_StringBody_ArrivesIntactWithItsFraming()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/submit"),
                content: new StringContent("name=value&other=1", Encoding.UTF8, "application/x-www-form-urlencoded"));

            (await SendAsync(client, request)).Response.Dispose();

            var seen = server.Single();

            Assert.Equal("POST", seen.Method);
            Assert.Equal("18", seen.Header("Content-Length"));
            Assert.StartsWith("application/x-www-form-urlencoded", seen.Header("Content-Type"));
            Assert.Equal("name=value&other=1", seen.BodyText);
        }

        [Fact]
        public async Task Post_UnicodeBody_ArrivesAsUtf8()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            const string text = "caf\u00e9 \u2713 \u0633\u0644\u0627\u0645 \U0001F600";
            using var request = NewRequest(server.Url(), content: new StringContent(text, Encoding.UTF8, "text/plain"));

            (await SendAsync(client, request)).Response.Dispose();

            var seen = server.Single();

            Assert.Equal(Encoding.UTF8.GetByteCount(text).ToString(), seen.Header("Content-Length"));
            Assert.Equal(text, seen.BodyText);
        }

        [Fact]
        public async Task Post_BinaryBodyOfOneMegabyte_ArrivesBitForBit()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            var payload = new byte[1024 * 1024];
            new Random(42).NextBytes(payload);
            using var request = NewRequest(server.Url(), content: new ByteArrayContent(payload));

            (await SendAsync(client, request)).Response.Dispose();

            var seen = server.Single();

            Assert.Equal(payload.Length.ToString(), seen.Header("Content-Length"));
            Assert.Equal(SHA256.HashData(payload), SHA256.HashData(seen.Body));
        }

        [Theory]
        [InlineData("PUT")]
        [InlineData("DELETE")]
        [InlineData("PATCH")]
        [InlineData("OPTIONS")]
        public async Task OtherMethods_ReachTheServerVerbatim_WithTheirBody(string method)
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/resource/1"), new HttpMethod(method),
                new StringContent("payload", Encoding.UTF8, "text/plain"));

            (await SendAsync(client, request)).Response.Dispose();

            var seen = server.Single();

            Assert.Equal(method, seen.Method);
            Assert.Equal("payload", seen.BodyText);
        }

        // ---- response handling ------------------------------------------------------------------------------

        [Theory]
        [InlineData(200, "OK")]
        [InlineData(201, "Created")]
        [InlineData(400, "Bad Request")]
        [InlineData(404, "Not Found")]
        [InlineData(500, "Internal Server Error")]
        [InlineData(503, "Service Unavailable")]
        public async Task StatusCodes_AreReportedExactly_AndErrorBodiesAreReadToo(int status, string reason)
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Status(status, reason, $"body for {status}",
                ("X-Reason", reason)));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal(status, (int)response.StatusCode);
                Assert.Equal($"body for {status}", body);
                Assert.Equal(reason, response["X-Reason"]);
            }
        }

        [Fact]
        public async Task NoContent_HasAnEmptyBody()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Raw("HTTP/1.1 204 No Content\r\n\r\n"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                Assert.Equal("", body);
            }
        }

        [Fact]
        public async Task HeadRequest_ReturnsTheHeadersWithoutReadingABody()
        {
            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Raw("HTTP/1.1 200 OK\r\nContent-Length: 5000\r\nX-Head: yes\r\n\r\n"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url(), HttpMethod.Head);

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("yes", response["X-Head"]);
                Assert.Equal("", body);
            }
        }

        [Fact]
        public async Task LargeResponse_OfFiveMegabytes_IsReceivedBitForBit()
        {
            var payload = new byte[5 * 1024 * 1024];
            new Random(7).NextBytes(payload);

            await using var server = new RecordingHttp1Server(_ => ServerReply.Status(200, "OK", payload));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            using var response = await client.SendAsync(request).WithinAsync("large download hung");
            var received = await response.Content.ReadAsByteArrayAsync();

            Assert.Equal(payload.Length, received.Length);
            Assert.Equal(SHA256.HashData(payload), SHA256.HashData(received));
        }

        [Fact]
        public async Task BinaryBodyWithEveryByteValue_IsNotCorrupted()
        {
            var payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

            await using var server = new RecordingHttp1Server(_ => ServerReply.Status(200, "OK", payload));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            using var response = await client.SendAsync(request).WithinAsync("request hung");

            Assert.Equal(payload, await response.Content.ReadAsByteArrayAsync());
        }

        [Fact]
        public async Task ChunkedResponse_IsDecodedOverTheWire()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Chunked("first ", "second ", "third"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("first second third", body);
            }
        }

        [Fact]
        public async Task ResponseWrittenInTinySegments_IsReassembled()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Ok("segmented body", ("X-Seg", "1")))
            {
                WriteChunkSize = 3
            };
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("segmented body", body);
                Assert.Equal("1", response["X-Seg"]);
            }
        }

        [Fact]
        public async Task ResponseWithoutLength_ThatArrivesTogetherWithTheClose_IsNotLost()
        {
            // Regression: the part of the body that arrived with the headers used to be dropped when the server
            // closed the connection right away (HTTP/1.0 style servers, "Connection: close" without a length).
            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Raw("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nthe whole body", close: true));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("the whole body", body);
            }
        }

        [Fact]
        public async Task GzipResponse_IsDecompressedForTheCaller()
        {
            var compressed = new MemoryStream();

            using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes("gzip over the wire"));
            }

            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Status(200, "OK", compressed.ToArray(), ("Content-Encoding", "gzip")));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("gzip over the wire", body);
            }
        }

        [Fact]
        public async Task ReadResponseContentDisabled_ReturnsTheHeadersOnly_AndTheClientStaysUsable()
        {
            await using var server = new RecordingHttp1Server(request =>
                ServerReply.Ok(request.Target == "/one" ? "not wanted" : $"{request.Method} {request.Target}", ("X-Seen", "1")));
            using var client = new FetchClient { ReadResponseContent = false };
            using var first = NewRequest(server.Url("/one"));

            var (response, body) = await SendAsync(client, first);
            using (response)
            {
                Assert.Equal("1", response["X-Seen"]);
                Assert.Equal("", body);
            }

            client.ReadResponseContent = true;
            using var second = NewRequest(server.Url("/two"));

            var (secondResponse, secondBody) = await SendAsync(client, second);
            using (secondResponse)
            {
                Assert.Equal("GET /two", secondBody);
            }

            Assert.Equal(2, server.AcceptedConnections);
        }

        // ---- connection reuse -------------------------------------------------------------------------------

        [Fact]
        public async Task WithKeepAlive_SequentialRequestsReuseOneConnection()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();

            for (int i = 0; i < 25; i++)
            {
                using var request = NewRequest(server.Url($"/n/{i}"), connection: "keep-alive");
                var (response, body) = await SendAsync(client, request);

                using (response)
                {
                    Assert.Equal($"GET /n/{i}", body);
                }
            }

            Assert.Equal(1, server.AcceptedConnections);
            Assert.Equal(25, server.Requests.Count);
            Assert.True(server.Requests.All(r => r.ConnectionId == 1));
        }

        [Fact]
        public async Task ByDefault_EveryRequestUsesItsOwnConnection()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();

            for (int i = 0; i < 4; i++)
            {
                using var request = NewRequest(server.Url());
                (await SendAsync(client, request)).Response.Dispose();
            }

            Assert.Equal(4, server.AcceptedConnections);
        }

        [Fact]
        public async Task ServerClosingAKeepAliveConnection_DoesNotBreakTheNextRequest()
        {
            int served = 0;
            await using var server = new RecordingHttp1Server(request =>
                Interlocked.Increment(ref served) == 1
                    ? ServerReply.Raw("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\none", close: true)
                    : ServerReply.Ok("two"));
            using var client = new FetchClient();

            using var first = NewRequest(server.Url(), connection: "keep-alive");
            Assert.Equal("one", (await SendAsync(client, first)).Body);

            using var second = NewRequest(server.Url(), connection: "keep-alive");
            Assert.Equal("two", (await SendAsync(client, second)).Body);

            Assert.Equal(2, server.AcceptedConnections);
        }

        // ---- redirects --------------------------------------------------------------------------------------

        [Theory]
        [InlineData(301)]
        [InlineData(302)]
        [InlineData(303)]
        [InlineData(307)]
        public async Task Redirects_AreFollowed_WithRelativeLocations(int status)
        {
            await using var server = new RecordingHttp1Server(request => request.Target switch
            {
                "/start" => ServerReply.Redirect(status, "/final?from=start"),
                _ => ServerReply.Ok($"landed on {request.Target}")
            });
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/start"));

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal("landed on /final?from=start", body);
            }

            Assert.Equal(new[] { "/start", "/final?from=start" }, server.Requests.Select(r => r.Target).ToArray());
        }

        [Fact]
        public async Task ARedirectChain_IsFollowedHopByHop()
        {
            await using var server = new RecordingHttp1Server(request => request.Target switch
            {
                "/1" => ServerReply.Redirect(302, "/2"),
                "/2" => ServerReply.Redirect(301, "/3"),
                "/3" => ServerReply.Redirect(303, "/4"),
                _ => ServerReply.Ok("end of the chain")
            });
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/1"));

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("end of the chain", body);
            }

            Assert.Equal(4, server.Requests.Count);
        }

        [Theory]
        [InlineData(301)]
        [InlineData(302)]
        [InlineData(303)]
        public async Task APostRedirect_BecomesAGetWithoutTheBody(int status)
        {
            await using var server = new RecordingHttp1Server(request => request.Target == "/form"
                ? ServerReply.Redirect(status, "/result")
                : ServerReply.Ok("result page"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/form"),
                content: new StringContent("secret=1", Encoding.UTF8, "text/plain"));

            (await SendAsync(client, request)).Response.Dispose();

            var second = server.Requests[1];

            Assert.Equal("GET", second.Method);
            Assert.Equal(0, second.Body.Length);
            Assert.Null(second.Header("Content-Length"));
            Assert.Null(second.Header("Content-Type"));
        }

        [Fact]
        public async Task Redirect307_KeepsTheMethodAndTheBody()
        {
            await using var server = new RecordingHttp1Server(request => request.Target == "/form"
                ? ServerReply.Redirect(307, "/again")
                : ServerReply.Ok("accepted"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/form"),
                content: new StringContent("keep=me", Encoding.UTF8, "text/plain"));

            (await SendAsync(client, request)).Response.Dispose();

            var second = server.Requests[1];

            Assert.Equal("POST", second.Method);
            Assert.Equal("keep=me", second.BodyText);
        }

        [Fact]
        public async Task ARedirectToAnotherServer_UsesTheNewHostAndPort()
        {
            await using var target = new RecordingHttp1Server(_ => ServerReply.Ok("second server"));
            await using var origin = new RecordingHttp1Server(_ => ServerReply.Redirect(302, target.Url("/moved")));
            using var client = new FetchClient();
            using var request = NewRequest(origin.Url("/start"));

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("second server", body);
            }

            Assert.Equal($"127.0.0.1:{target.Port}", target.Single().Header("Host"));
            Assert.Equal("/moved", target.Single().Target);
        }

        [Fact]
        public async Task CookiesSetByARedirect_AreSentOnTheNextHop()
        {
            await using var server = new RecordingHttp1Server(request => request.Target == "/login"
                ? ServerReply.Redirect(302, "/home", ("Set-Cookie", "session=abc123; Path=/"))
                : ServerReply.Ok("home"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/login"));

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Null(server.Requests[0].Header("Cookie"));
            Assert.Equal("session=abc123", server.Requests[1].Header("Cookie"));
        }

        [Fact]
        public async Task AutoRedirectDisabled_ReturnsTheRedirectResponse()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Redirect(302, "/elsewhere"));
            using var client = new FetchClient { AllowAutoRedirect = false };
            using var request = NewRequest(server.Url("/start"));

            var (response, _) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                Assert.Equal("/elsewhere", response.Location);
            }

            Assert.Equal(1, server.Requests.Count);
        }

        [Fact]
        public async Task ARedirectLoop_IsStoppedAfterTheConfiguredNumberOfRedirects()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Redirect(302, "/loop"));
            using var client = new FetchClient { MaxNumberOfRedirects = 3 };
            using var request = NewRequest(server.Url("/loop"));

            await Assert.ThrowsAnyAsync<Exception>(async () => await client.SendAsync(request));

            Assert.Equal(4, server.Requests.Count); // the request itself and three followed redirects
        }

        // ---- broken connections and retries -----------------------------------------------------------------

        [Fact]
        public async Task ServerClosingWithoutAResponse_AnIdempotentRequestIsRetried()
        {
            int calls = 0;
            await using var server = new RecordingHttp1Server(_ =>
                Interlocked.Increment(ref calls) == 1 ? ServerReply.Abort() : ServerReply.Ok("second try"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("second try", body);
            }

            Assert.Equal(2, server.Requests.Count);
        }

        [Fact]
        public async Task ServerClosingWithoutAResponse_APostIsNeverRepeated()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Abort());
            using var client = new FetchClient();
            using var request = NewRequest(server.Url(), content: new StringContent("charge the card"));

            await Assert.ThrowsAnyAsync<IOException>(async () => await client.SendAsync(request));

            Assert.Equal(1, server.Requests.Count);
        }

        [Fact]
        public async Task RetriesDisabled_ReportsTheFirstFailure()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Abort());
            using var client = new FetchClient { MaxAutomaticRetries = 0 };
            using var request = NewRequest(server.Url());

            await Assert.ThrowsAnyAsync<IOException>(async () => await client.SendAsync(request));

            Assert.Equal(1, server.Requests.Count);
        }

        [Fact]
        public async Task ARequestThatKeepsFailing_GivesUpAfterTheConfiguredRetries()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Abort());
            using var client = new FetchClient { MaxAutomaticRetries = 2 };
            using var request = NewRequest(server.Url());

            await Assert.ThrowsAnyAsync<IOException>(async () => await client.SendAsync(request));

            Assert.Equal(3, server.Requests.Count); // the first attempt and two retries
        }

        [Fact]
        public async Task AMalformedResponse_IsAProtocolError_AndIsNotRetried()
        {
            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Raw("HTTP/1.1 200 OK\r\nContent-Length: abc\r\n\r\n"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            await Assert.ThrowsAsync<Http1ProtocolException>(async () => await client.SendAsync(request));

            Assert.Equal(1, server.Requests.Count);
        }

        [Fact]
        public async Task ConnectionRefused_FailsFast_WithoutHangingTheClient()
        {
            int port;

            await using (var server = new RecordingHttp1Server())
            {
                port = server.Port;
            }

            using var client = new FetchClient { MaxAutomaticRetries = 0 };
            using var request = NewRequest($"http://127.0.0.1:{port}/");

            await Assert.ThrowsAnyAsync<Exception>(async () => await client.SendAsync(request).WithinAsync("connect hung"));
        }

        [Fact]
        public async Task AClientThatFailedOnce_KeepsWorkingForLaterRequests()
        {
            int calls = 0;
            await using var server = new RecordingHttp1Server(_ =>
                Interlocked.Increment(ref calls) == 1
                    ? ServerReply.Raw("garbage\r\n\r\n", close: true)
                    : ServerReply.Ok("recovered"));
            using var client = new FetchClient { MaxAutomaticRetries = 0 };

            using var bad = NewRequest(server.Url());
            await Assert.ThrowsAnyAsync<Exception>(async () => await client.SendAsync(bad));

            using var good = NewRequest(server.Url());
            Assert.Equal("recovered", (await SendAsync(client, good)).Body);
        }
    }
}
