using System.IO.Compression;
using System.Net;
using System.Text;
using Xunit;

namespace MVNet.Test.KnownIssues
{
    /// <summary>
    /// Defects of the library that were found while writing the health suite and are <b>not fixed yet</b>. Each one
    /// is a precise, failing specification of the correct behavior and is skipped only so that the suite stays green;
    /// remove the <c>Skip</c> argument when the defect is fixed, and the test becomes a regression test.
    /// <para>
    /// (Every skipped test here was run with its skip removed and failed for the reason given.)
    /// </para>
    /// </summary>
    public sealed class KnownIssueTests
    {
        // ---- cookies ------------------------------------------------------------------------------------------

        [Fact(Skip = "Known defect: HttpRequest.CollectHeaders builds the Cookie header from the raw (percent-escaped) " +
                     "values of CookieStorage.GetCookies instead of GetCookieHeader, so a cookie value such as " +
                     "'511=a/b+c==' is sent back as '511%3Da%2Fb%2Bc%3D%3D'. A server that set the cookie does not recognize it.")]
        public async Task CookieValues_AreSentBackExactlyAsTheServerSetThem()
        {
            await using var server = new RecordingHttp1Server(request => request.Target == "/set"
                ? ServerReply.Redirect(302, "/check", ("Set-Cookie", "NID=511=AbC_d-e/f+g==; Path=/"))
                : ServerReply.Ok("ok"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url("/set")) { Version = HttpVersion.Version11 };

            (await client.SendAsync(request)).Dispose();

            Assert.Equal("NID=511=AbC_d-e/f+g==", server.Requests[1].Header("Cookie"));
        }

        [Fact(Skip = "Known defect: CookieStorage ignores the Max-Age attribute, so 'Max-Age=0' (the standard way to " +
                     "delete a cookie) leaves the cookie in the jar.")]
        public void MaxAgeZero_DeletesTheCookie()
        {
            var jar = new CookieStorage();
            var site = new Uri("https://example.test/");

            jar.Set(site, "a=1; Path=/");
            jar.Set(site, "a=2; Path=/; Max-Age=0");

            Assert.True(!jar.Contains(site, "a"));
        }

        [Fact(Skip = "Known defect: a cookie that arrives with a past Expires date and a non-empty value (for example " +
                     "'sid=deleted; Expires=Thu, 01 Jan 1970 ...', what PHP and many frameworks send to log a user out) is " +
                     "ignored (IgnoreSetForExpiredCookies) instead of deleting the stored cookie, so the stale cookie keeps " +
                     "being sent.")]
        public void ACookieThatArrivesAlreadyExpired_DeletesTheStoredOne()
        {
            var jar = new CookieStorage();
            var site = new Uri("https://example.test/");

            jar.Set(site, "sid=1; Path=/");
            jar.Set(site, "sid=deleted; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT");

            Assert.True(!jar.Contains(site, "sid"));
        }

        // ---- HTTP/1.1 response parsing ----------------------------------------------------------------------------

        [Fact(Skip = "Known defect: HttpResponseBuilder.ProcessHeaderLine reads headerValuespan[0] without checking the " +
                     "length, so a header with an empty value ('X-Empty:') throws IndexOutOfRangeException and the whole " +
                     "response is lost. Empty header values are legal (RFC 9110, 5.5).")]
        public async Task AResponseHeaderWithAnEmptyValue_IsAccepted()
        {
            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Raw("HTTP/1.1 200 OK\r\nX-Empty:\r\nContent-Length: 2\r\n\r\nhi"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url()) { Version = HttpVersion.Version11 };

            using var response = await client.SendAsync(request);

            Assert.Equal("hi", await response.Content.ReadAsStringAsync());
            Assert.Equal("", response["X-Empty"]);
        }

        [Fact(Skip = "Known defect: only a single leading space of a header value is trimmed. Optional whitespace " +
                     "(any number of spaces and tabs, also trailing) is not part of the value (RFC 9110, 5.5).")]
        public async Task HeaderValues_AreTrimmedOfAllOptionalWhitespace()
        {
            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Raw("HTTP/1.1 200 OK\r\nX-Padded:    value \t\r\nContent-Length: 0\r\n\r\n"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url()) { Version = HttpVersion.Version11 };

            using var response = await client.SendAsync(request);

            Assert.Equal("value", response["X-Padded"]);
        }

        [Fact(Skip = "Known defect: response headers are stored in a dictionary, so a repeated header (Link, Vary, Via, " +
                     "Warning, ...) keeps only its last occurrence. Set-Cookie is the only repeated header that is handled.")]
        public async Task RepeatedResponseHeaders_KeepEveryValue()
        {
            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Raw("HTTP/1.1 200 OK\r\nLink: <a>; rel=a\r\nLink: <b>; rel=b\r\nContent-Length: 0\r\n\r\n"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url()) { Version = HttpVersion.Version11 };

            using var response = await client.SendAsync(request);

            Assert.Contains("<a>", response["Link"]);
            Assert.Contains("<b>", response["Link"]);
        }

        // ---- redirects --------------------------------------------------------------------------------------------

        [Fact(Skip = "Known defect: HttpResponse.HasRedirect is true for every response that has a Location header, so a " +
                     "'201 Created' with Location is followed as if it were a redirect (and a GET is sent to the new resource).")]
        public async Task ACreatedResponseWithALocation_IsNotFollowed()
        {
            await using var server = new RecordingHttp1Server(request => request.Method == "POST"
                ? ServerReply.Status(201, "Created", "created", ("Location", "/items/42"))
                : ServerReply.Ok("the item"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url("/items"))
            {
                Version = HttpVersion.Version11,
                Method = HttpMethod.Post,
                Content = new StringContent("new item")
            };

            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal(1, server.Requests.Count);
        }

        [Fact(Skip = "Known defect: a 3xx without a Location header (304 Not Modified, 300 Multiple Choices) makes the " +
                     "client throw 'no Location header received' instead of returning the response.")]
        public async Task NotModified_IsReturnedToTheCaller()
        {
            await using var server = new RecordingHttp1Server(_ =>
                ServerReply.Raw("HTTP/1.1 304 Not Modified\r\nETag: \"v1\"\r\n\r\n"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url()) { Version = HttpVersion.Version11 };

            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        }

        [Fact(Skip = "Known defect: only 307 keeps the method and the body. 308 Permanent Redirect (RFC 9110, 15.4.9) is " +
                     "handled like 301/302: a POST silently becomes a GET and its body is dropped.")]
        public async Task Redirect308_KeepsTheMethodAndTheBody()
        {
            await using var server = new RecordingHttp1Server(request => request.Target == "/old"
                ? ServerReply.Redirect(308, "/new")
                : ServerReply.Ok("accepted"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url("/old"))
            {
                Version = HttpVersion.Version11,
                Method = HttpMethod.Post,
                Content = new StringContent("keep=me")
            };

            (await client.SendAsync(request)).Dispose();

            Assert.Equal("POST", server.Requests[1].Method);
            Assert.Equal("keep=me", server.Requests[1].BodyText);
        }

        [Fact(Skip = "Known defect: a redirect to another host forwards the Authorization header (and a manually set " +
                     "Cookie header). Credentials must not leave the origin they were meant for.")]
        public async Task ACrossOriginRedirect_DoesNotForwardTheAuthorizationHeader()
        {
            await using var other = new RecordingHttp1Server();
            await using var origin = new RecordingHttp1Server(_ => ServerReply.Redirect(302, other.Url("/stolen")));
            using var client = new FetchClient();
            using var request = new HttpRequest(origin.Url("/api")) { Version = HttpVersion.Version11 };
            request.AddHeader("Authorization", "Bearer secret-token");

            (await client.SendAsync(request)).Dispose();

            // 127.0.0.1 on two ports are two origins.
            Assert.Null(other.Single().Header("Authorization"));
        }

        [Fact(Skip = "Known defect: a malformed Location header makes FetchClient dereference a null Uri " +
                     "(NullReferenceException) instead of reporting the malformed redirect.")]
        public async Task AMalformedLocation_IsReportedAsAnIoOrProtocolError()
        {
            await using var server = new RecordingHttp1Server(_ => ServerReply.Redirect(302, "http://"));
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url()) { Version = HttpVersion.Version11 };

            var error = await Assert.ThrowsAnyAsync<Exception>(async () => await client.SendAsync(request));

            Assert.True(error is not NullReferenceException, "a bad server response must not surface as a NullReferenceException");
        }

        // ---- content encoding -------------------------------------------------------------------------------------

        [Fact(Skip = "Known defect: ContentDecoder decodes 'deflate' with DeflateStream (raw deflate), but the HTTP " +
                     "'deflate' coding is the zlib format (RFC 9110, 8.4.1.2) that real servers send, so the body fails with " +
                     "InvalidDataException.")]
        public void Deflate_InTheZlibFormat_IsDecoded()
        {
            var original = Encoding.UTF8.GetBytes("zlib wrapped deflate body");
            var compressed = new MemoryStream();

            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(original);
            }

            using var decoded = ContentDecoder.Decompress(new MemoryStream(compressed.ToArray()), "deflate");
            var result = new MemoryStream();
            decoded.CopyTo(result);

            Assert.Equal(original, result.ToArray());
        }

        [Fact(Skip = "Known defect: only the first value of Content-Encoding is looked at and it must be one of " +
                     "gzip/deflate/br. 'gzip, br', 'x-gzip' or 'zstd' make the whole request fail with " +
                     "InvalidOperationException instead of decoding the stack of codings or returning the raw body.")]
        public void AStackOfContentEncodings_IsDecodedInReverseOrder()
        {
            var original = Encoding.UTF8.GetBytes("double encoded");
            var inner = new MemoryStream();

            using (var gzip = new GZipStream(inner, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(original);
            }

            var outer = new MemoryStream();

            using (var brotli = new BrotliStream(outer, CompressionLevel.Optimal, leaveOpen: true))
            {
                brotli.Write(inner.ToArray());
            }

            using var decoded = ContentDecoder.Decompress(new MemoryStream(outer.ToArray()), "gzip, br");
            var result = new MemoryStream();
            decoded.CopyTo(result);

            Assert.Equal(original, result.ToArray());
        }

        // ---- requests ---------------------------------------------------------------------------------------------

        [Fact(Skip = "Known defect: a POST with an empty body is sent without 'Content-Length: 0'. HTTP/1.1 servers may " +
                     "wait for a body or answer 411 Length Required (RFC 9110, 8.6).")]
        public async Task APostWithAnEmptyBody_SendsAContentLengthOfZero()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            using var request = new HttpRequest(server.Url("/empty"))
            {
                Version = HttpVersion.Version11,
                Method = HttpMethod.Post,
                Content = new StringContent("")
            };

            (await client.SendAsync(request)).Dispose();

            Assert.Equal("0", server.Single().Header("Content-Length"));
        }

        // ---- proxies ----------------------------------------------------------------------------------------------

        [Fact(Skip = "Known defect (privacy): ProxyClient.Parse returns NoProxyClient for a scheme it does not know " +
                     "(for example 'socks5h://' or 'https://'), so every request silently bypasses the proxy and exposes " +
                     "the real IP address. An unsupported scheme must fail closed.")]
        public void AnUnsupportedProxyScheme_FailsInsteadOfConnectingDirectly()
        {
            Assert.ThrowsAny<Exception>(() => ProxyClient.Parse("socks5h://127.0.0.1:1080"));
            Assert.ThrowsAny<Exception>(() => ProxyClient.Parse("https://127.0.0.1:8080"));
        }

        [Fact(Skip = "Known defect: Socks5ProxyClient reads the handshake replies with a single ReadAsync and treats the " +
                     "still-default zero byte as success, so a reply that arrives in pieces (or a closed connection) is " +
                     "mishandled. The replies have to be read with ReadExactly.")]
        public async Task Socks5_ASplitHandshakeReply_IsHandled()
        {
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(ProxyProtocol.Socks5)
            {
                SplitWriteSize = 1,
                SplitWriteDelay = TimeSpan.FromMilliseconds(15)
            };
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));
            using var request = new HttpRequest(target.Url("/split")) { Version = HttpVersion.Version11 };

            using var response = await client.SendAsync(request);

            Assert.Equal("GET /split", await response.Content.ReadAsStringAsync());
        }

        // ---- HTTP/2 timeouts ----------------------------------------------------------------------------------------

        [Fact(Skip = "Known limitation: the inactivity timeout of an HTTP/2 request looks at the activity of the whole " +
                     "connection. While other streams keep delivering data, a stream whose response never comes does not " +
                     "time out (only RequestTimeout would end it).")]
        public async Task Http2_AStreamThatNeverAnswers_TimesOutWhileOtherStreamsAreBusy()
        {
            await using var server = new RecordingHttp2Server();
            server.AsyncHandler = async request =>
            {
                if (request.Path == "/never")
                {
                    await Task.Delay(TimeSpan.FromMinutes(5));
                }

                return H2Reply.Ok("ok");
            };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromMilliseconds(500) };

            using var cts = new CancellationTokenSource();
            var busy = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    using var chatter = new HttpRequest(server.Url("/chatter")) { Version = HttpVersion.Version20 };
                    (await client.SendAsync(chatter)).Dispose();
                    await Task.Delay(50);
                }
            });

            try
            {
                using var stuck = new HttpRequest(server.Url("/never")) { Version = HttpVersion.Version20 };

                await Assert.ThrowsAsync<TimeoutException>(async () => await client.SendAsync(stuck)
                    .WithinAsync("the silent stream never timed out", TimeSpan.FromSeconds(10)));
            }
            finally
            {
                cts.Cancel();
                await busy;
            }
        }
    }
}
