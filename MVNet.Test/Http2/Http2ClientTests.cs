using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MVNet.Protocols.Http2;
using Xunit;

namespace MVNet.Test.Http2
{
    /// <summary>
    /// End-to-end HTTP/2 against <see cref="RecordingHttp2Server"/>, a server that enforces the protocol rules a
    /// client must obey (flow control windows, framing, header block reassembly) and records what the client sent:
    /// pseudo headers, settings, window updates, pings and bodies.
    /// </summary>
    public sealed class Http2ClientTests
    {
        private static HttpRequest NewRequest(string url, HttpMethod? method = null, HttpContent? content = null)
            => new(url)
            {
                Version = HttpVersion.Version20,
                Method = method ?? (content == null ? HttpMethod.Get : HttpMethod.Post),
                Content = content
            };

        private static async Task<(HttpResponse Response, string Body)> SendAsync(FetchClient client, HttpRequest request)
        {
            var response = await client.SendAsync(request).WithinAsync("the HTTP/2 request did not complete");
            var body = await response.Content.ReadAsStringAsync();

            return (response, body);
        }

        // ---- what the client puts on the wire ---------------------------------------------------------------

        [Fact]
        public async Task Get_SendsThePseudoHeadersFirst_InTheBrowserOrder()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/a/b?c=d&e=%20f"));

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal(new Version(2, 0), response.Version);
                Assert.Equal("GET /a/b?c=d&e=%20f", body);
            }

            var seen = server.Single();

            Assert.Equal(new[] { ":method", ":authority", ":scheme", ":path" },
                seen.Headers.Take(4).Select(h => h.Key).ToArray());
            Assert.Equal("GET", seen.Method);
            Assert.Equal($"127.0.0.1:{server.Port}", seen.Authority);
            Assert.Equal("http", seen.Scheme);
            Assert.Equal("/a/b?c=d&e=%20f", seen.Path);
            Assert.Equal(1, seen.StreamId);
        }

        [Fact]
        public async Task HeaderNames_AreLowerCase_AndNoConnectionSpecificHeaderIsSent()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());
            request.AddHeader("User-Agent", "MVNet-Health");
            request.AddHeader("X-Mixed-Case", "Value");
            request.AddHeader("Connection", "keep-alive");
            request.AddHeader("Keep-Alive", "timeout=5");
            request.AddHeader("Transfer-Encoding", "chunked");
            request.AddHeader("Upgrade", "h2c");
            request.AddHeader("Proxy-Connection", "keep-alive");

            (await SendAsync(client, request)).Response.Dispose();

            var names = server.Single().Headers.Select(h => h.Key).ToList();

            Assert.True(names.All(n => n == n.ToLowerInvariant()), "RFC 9113 8.2.1: field names must be lower case");
            Assert.Equal("MVNet-Health", server.Single().Header("user-agent"));
            Assert.Equal("Value", server.Single().Header("x-mixed-case"));

            foreach (var forbidden in new[] { "connection", "keep-alive", "transfer-encoding", "upgrade", "proxy-connection", "host" })
            {
                Assert.DoesNotContain(forbidden, names);
            }
        }

        [Fact]
        public async Task ATeHeaderOtherThanTrailers_IsDropped_AndTrailersIsKept()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();

            using var gzip = NewRequest(server.Url("/gzip"));
            gzip.AddHeader("TE", "gzip");
            (await SendAsync(client, gzip)).Response.Dispose();

            using var trailers = NewRequest(server.Url("/trailers"));
            trailers.AddHeader("TE", "trailers");
            (await SendAsync(client, trailers)).Response.Dispose();

            Assert.Null(server.Requests.Single(r => r.Path == "/gzip").Header("te"));
            Assert.Equal("trailers", server.Requests.Single(r => r.Path == "/trailers").Header("te"));
        }

        [Fact]
        public async Task AUserHost_BecomesTheAuthority()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());
            request.AddHeader("Host", "virtual.test");

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Equal("virtual.test", server.Single().Authority);
        }

        [Fact]
        public async Task Post_Body_ArrivesIntact_WithAContentLength()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/submit"),
                content: new StringContent("field=value&x=\u2713", Encoding.UTF8, "application/x-www-form-urlencoded"));

            (await SendAsync(client, request)).Response.Dispose();

            var seen = server.Single();

            Assert.Equal("POST", seen.Method);
            Assert.Equal("field=value&x=\u2713", seen.BodyText);
            Assert.Equal(Encoding.UTF8.GetByteCount("field=value&x=\u2713").ToString(), seen.Header("content-length"));
            Assert.StartsWith("application/x-www-form-urlencoded", seen.Header("content-type"));
        }

        [Theory]
        [InlineData("PUT")]
        [InlineData("DELETE")]
        [InlineData("PATCH")]
        [InlineData("OPTIONS")]
        public async Task OtherMethods_ReachTheServerAsThePseudoMethod(string method)
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url(), new HttpMethod(method), new StringContent("x"));

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Equal(method, server.Single().Method);
            Assert.Equal("x", server.Single().BodyText);
        }

        [Fact]
        public async Task Cookies_AreSentInTheCookieHeader()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());
            request.AddCookie("session", "abc123");

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Equal("session=abc123", server.Single().Header("cookie"));
        }

        // ---- flow control, framing and large messages -------------------------------------------------------

        [Fact]
        public async Task Upload_OfTwoMegabytes_NeverExceedsTheWindowsTheServerGranted()
        {
            await using var server = new RecordingHttp2Server { AnnouncedInitialWindowSize = 16384 };
            using var client = new FetchClient();
            var payload = new byte[2 * 1024 * 1024];
            new Random(11).NextBytes(payload);
            using var request = NewRequest(server.Url("/upload"), content: new ByteArrayContent(payload));

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Equal(0, server.FlowControlViolations);
            Assert.Equal(payload.Length, server.Single().Body.Length);
            Assert.Equal(SHA256.HashData(payload), SHA256.HashData(server.Single().Body));
        }

        [Fact]
        public async Task Upload_WithATinyServerWindow_StillCompletes_ByWaitingForWindowUpdates()
        {
            await using var server = new RecordingHttp2Server { AnnouncedInitialWindowSize = 1000 };
            using var client = new FetchClient();
            var payload = new byte[300_000];
            new Random(12).NextBytes(payload);
            using var request = NewRequest(server.Url(), content: new ByteArrayContent(payload));

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Equal(0, server.FlowControlViolations);
            Assert.Equal(SHA256.HashData(payload), SHA256.HashData(server.Single().Body));
        }

        [Fact]
        public async Task Download_OfTwentyMegabytes_ProvesTheClientOpensItsReceiveWindows()
        {
            // The client's stream window is 6 MiB and its connection window 15 MiB. The server respects them, so a
            // 20 MiB response can only be delivered if the client keeps granting WINDOW_UPDATEs while reading.
            var payload = new byte[20 * 1024 * 1024];
            new Random(13).NextBytes(payload);

            await using var server = new RecordingHttp2Server(_ => new H2Reply { Body = payload });
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            using var response = await client.SendAsync(request).WithinAsync("20 MiB download stalled on flow control");
            var received = await response.Content.ReadAsByteArrayAsync();

            Assert.Equal(payload.Length, received.Length);
            Assert.Equal(SHA256.HashData(payload), SHA256.HashData(received));
            Assert.True(server.WindowUpdatesReceived > 2, "the client never sent a WINDOW_UPDATE while downloading");
        }

        [Fact]
        public async Task ManyLargeResponsesAtOnce_ShareTheConnectionWindowWithoutDeadlock()
        {
            await using var server = new RecordingHttp2Server(_ => H2Reply.OfSize(512 * 1024));
            using var client = new FetchClient();

            var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/big/{i}"));
                using var response = await client.SendAsync(request);

                return (await response.Content.ReadAsByteArrayAsync()).Length;
            })).WithinAsync("parallel large downloads stalled");

            Assert.True(results.All(length => length == 512 * 1024));
            Assert.Equal(1, server.AcceptedConnections);
        }

        [Fact]
        public async Task LargeRequestHeaders_AreSplitIntoContinuationFrames_AndReassembledByTheServer()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            var cookieValue = new string('c', 40_000);
            using var request = NewRequest(server.Url());
            request.AddHeader("X-Big", cookieValue);

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Equal(cookieValue, server.Single().Header("x-big"));
        }

        [Fact]
        public async Task LargeResponseHeaders_ArriveInContinuationFrames_AndAreDecoded()
        {
            var big = new string('h', 50_000);
            await using var server = new RecordingHttp2Server(_ => H2Reply.Ok("ok", ("x-big", big), ("x-after", "tail")));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("ok", body);
                Assert.Equal(big, response["x-big"]);
                Assert.Equal("tail", response["x-after"]);
            }
        }

        // ---- connection setup -------------------------------------------------------------------------------

        [Fact]
        public async Task TheClientAnnouncesItsSettings_AndOpensTheConnectionWindow()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            (await SendAsync(client, request)).Response.Dispose();

            var settings = server.ClientSettings;

            Assert.Equal(65536u, settings[0x1]);       // HEADER_TABLE_SIZE
            Assert.Equal(0u, settings[0x2]);           // ENABLE_PUSH: the client never accepts pushed streams
            Assert.Equal(6_291_456u, settings[0x4]);   // INITIAL_WINDOW_SIZE
            Assert.Equal(262_144u, settings[0x6]);     // MAX_HEADER_LIST_SIZE

            await TestSupport.UntilAsync(() => server.ConnectionWindowIncrements > 0, "no connection WINDOW_UPDATE");
            Assert.Equal(15_728_640L - 65_535L, server.ConnectionWindowIncrements);
        }

        [Fact]
        public async Task TheClient_AcknowledgesTheServerSettings()
        {
            await using var server = new RecordingHttp2Server { AnnouncedMaxConcurrentStreams = 50 };
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            (await SendAsync(client, request)).Response.Dispose();

            await TestSupport.UntilAsync(() => server.SettingsAcksReceived >= 1,
                "the client never acknowledged the SETTINGS frame of the server");
        }

        [Fact]
        public async Task AServerPing_IsAnsweredWithTheSameOpaqueData()
        {
            await using var server = new RecordingHttp2Server { PingOnConnect = true };
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            (await SendAsync(client, request)).Response.Dispose();

            await TestSupport.UntilAsync(() => server.PingAcks.Count >= 1, "the PING was never acknowledged");
            Assert.Equal("MVNetPNG", Encoding.ASCII.GetString(server.PingAcks[0]));
        }

        // ---- responses --------------------------------------------------------------------------------------

        [Theory]
        [InlineData(200)]
        [InlineData(201)]
        [InlineData(400)]
        [InlineData(404)]
        [InlineData(500)]
        [InlineData(503)]
        public async Task StatusCodes_AndTheirBodies_AreDelivered(int status)
        {
            await using var server = new RecordingHttp2Server(_ => new H2Reply
            {
                Status = status,
                Body = Encoding.UTF8.GetBytes($"status {status}"),
                Headers = { ("x-status", status.ToString()) }
            });
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal(status, (int)response.StatusCode);
                Assert.Equal($"status {status}", body);
                Assert.Equal(status.ToString(), response["x-status"]);
            }
        }

        [Fact]
        public async Task NoContent_HasAnEmptyBody_AndHeadHasNone()
        {
            await using var server = new RecordingHttp2Server(request => new H2Reply
            {
                Status = request.Method == "HEAD" ? 200 : 204,
                Headers = { ("content-length", "1000") }
            });
            using var client = new FetchClient();

            using var noContent = NewRequest(server.Url());
            var (first, firstBody) = await SendAsync(client, noContent);
            using (first)
            {
                Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
                Assert.Equal("", firstBody);
            }

            using var head = NewRequest(server.Url(), HttpMethod.Head);
            var (second, secondBody) = await SendAsync(client, head);
            using (second)
            {
                Assert.Equal(HttpStatusCode.OK, second.StatusCode);
                Assert.Equal("", secondBody);
            }
        }

        [Fact]
        public async Task ResponseTrailers_DoNotBreakTheBody()
        {
            await using var server = new RecordingHttp2Server(_ => new H2Reply
            {
                Body = Encoding.UTF8.GetBytes("body with trailers"),
                Trailers = { ("x-checksum", "123") }
            });
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("body with trailers", body);
            }
        }

        [Fact]
        public async Task GzipResponse_IsDecompressed()
        {
            var compressed = new MemoryStream();

            using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes("gzip over http2"));
            }

            await using var server = new RecordingHttp2Server(_ => new H2Reply
            {
                Body = compressed.ToArray(),
                Headers = { ("content-encoding", "gzip") }
            });
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("gzip over http2", body);
            }
        }

        [Fact]
        public async Task SetCookieHeaders_GoToTheCookieStorage_EachOne()
        {
            await using var server = new RecordingHttp2Server(_ => new H2Reply
            {
                Body = Encoding.UTF8.GetBytes("ok"),
                Headers = { ("set-cookie", "a=1; Path=/"), ("set-cookie", "b=2; Path=/") }
            });
            using var client = new FetchClient();
            using var request = NewRequest(server.Url());

            (await SendAsync(client, request)).Response.Dispose();

            Assert.True(request.Cookies.Contains(request.Uri, "a"));
            Assert.True(request.Cookies.Contains(request.Uri, "b"));
        }

        [Fact]
        public async Task ReadResponseContentDisabled_ReturnsHeadersWithoutTheBody()
        {
            await using var server = new RecordingHttp2Server(_ => new H2Reply
            {
                Body = new byte[100_000],
                Headers = { ("x-seen", "1") }
            });
            using var client = new FetchClient { ReadResponseContent = false };
            using var request = NewRequest(server.Url());

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("1", response["x-seen"]);
                Assert.Equal("", body);
            }
        }

        // ---- redirects over HTTP/2 ----------------------------------------------------------------------------

        [Fact]
        public async Task Redirects_AreFollowed_AndCookiesTravelWithThem()
        {
            await using var server = new RecordingHttp2Server(request => request.Path == "/login"
                ? new H2Reply { Status = 302, Headers = { ("location", "/home"), ("set-cookie", "sid=xyz; Path=/") } }
                : H2Reply.Ok("home"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/login"));

            var (response, body) = await SendAsync(client, request);
            using (response)
            {
                Assert.Equal("home", body);
            }

            Assert.Equal(new[] { "/login", "/home" }, server.Requests.Select(r => r.Path).ToArray());
            Assert.Equal("sid=xyz", server.Requests[1].Header("cookie"));
        }

        [Fact]
        public async Task APostRedirect302_BecomesAGetWithoutTheBody()
        {
            await using var server = new RecordingHttp2Server(request => request.Path == "/form"
                ? new H2Reply { Status = 302, Headers = { ("location", "/done") } }
                : H2Reply.Ok("done"));
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/form"), content: new StringContent("data"));

            (await SendAsync(client, request)).Response.Dispose();

            Assert.Equal("GET", server.Requests[1].Method);
            Assert.Equal(0, server.Requests[1].Body.Length);
        }

        // ---- multiplexing ---------------------------------------------------------------------------------------

        [Fact]
        public async Task SequentialRequests_ReuseOneConnection_WithIncreasingOddStreamIds()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();

            for (int i = 0; i < 12; i++)
            {
                using var request = NewRequest(server.Url($"/s/{i}"));
                (await SendAsync(client, request)).Response.Dispose();
            }

            Assert.Equal(1, server.AcceptedConnections);
            Assert.Equal(Enumerable.Range(0, 12).Select(i => 2 * i + 1).ToArray(),
                server.Requests.Select(r => r.StreamId).ToArray());
        }

        [Fact]
        public async Task ConcurrentRequests_AreMultiplexedOnOneConnection()
        {
            await using var server = new RecordingHttp2Server();
            server.AsyncHandler = async request =>
            {
                await Task.Delay(300);
                return H2Reply.Ok(request.Path!);
            };
            using var client = new FetchClient();

            var bodies = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/m/{i}"));
                var (response, body) = await SendAsync(client, request);
                response.Dispose();

                return body;
            })).WithinAsync("multiplexed requests deadlocked");

            Assert.Equal(Enumerable.Range(0, 40).Select(i => $"/m/{i}").ToArray(), bodies);
            Assert.Equal(1, server.AcceptedConnections);
            Assert.True(server.MaxConcurrentStreams >= 20,
                $"the server saw at most {server.MaxConcurrentStreams} concurrent streams: the client serialized the requests");
        }

        [Fact]
        public async Task EveryResponse_IsDeliveredToTheRequestThatAskedForIt()
        {
            var random = new Random(99);
            var delays = Enumerable.Range(0, 120).Select(_ => random.Next(0, 80)).ToArray();

            await using var server = new RecordingHttp2Server();
            server.AsyncHandler = async request =>
            {
                int index = int.Parse(request.Path!["/r/".Length..]);
                await Task.Delay(delays[index]);

                return H2Reply.Ok($"answer-{index}", ("x-index", index.ToString()));
            };
            using var client = new FetchClient();

            var results = await Task.WhenAll(Enumerable.Range(0, 120).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/r/{i}"));
                var (response, body) = await SendAsync(client, request);
                using (response)
                {
                    return (i, body, header: response["x-index"]);
                }
            })).WithinAsync("responses were lost");

            Assert.True(results.All(r => r.body == $"answer-{r.i}" && r.header == r.i.ToString()),
                "a response was delivered to the wrong request");
        }

        [Fact]
        public async Task TheServersConcurrentStreamLimit_IsHonored_AndEveryRequestStillCompletes()
        {
            await using var server = new RecordingHttp2Server { AnnouncedMaxConcurrentStreams = 3 };
            server.AsyncHandler = async request =>
            {
                await Task.Delay(100);
                return H2Reply.Ok("ok");
            };
            using var client = new FetchClient();

            await Task.WhenAll(Enumerable.Range(0, 24).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/limit/{i}"));
                (await SendAsync(client, request)).Response.Dispose();
            })).WithinAsync("requests queued behind the stream limit never completed");

            Assert.True(server.MaxConcurrentStreams <= 3,
                $"the server announced a limit of 3 but saw {server.MaxConcurrentStreams} concurrent streams");
            Assert.Equal(1, server.AcceptedConnections);
            Assert.Equal(24, server.Requests.Count);
        }

        [Fact]
        public async Task CancellingOneRequest_DoesNotAffectTheOthersOnTheSameConnection()
        {
            await using var server = new RecordingHttp2Server();
            server.AsyncHandler = async request =>
            {
                await Task.Delay(400);
                return H2Reply.Ok(request.Path!);
            };
            using var client = new FetchClient();
            using var cts = new CancellationTokenSource();

            var cancelled = Task.Run(async () =>
            {
                using var request = NewRequest(server.Url("/cancelled"));
                await client.SendAsync(request, cts.Token);
            });

            var others = Enumerable.Range(0, 10).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/other/{i}"));
                return (await SendAsync(client, request)).Body;
            }).ToArray();

            await Task.Delay(100);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);

            var bodies = await Task.WhenAll(others).WithinAsync("cancelling one request hung the others");

            Assert.Equal(Enumerable.Range(0, 10).Select(i => $"/other/{i}").ToArray(), bodies);
            Assert.Equal(1, server.AcceptedConnections);

            await TestSupport.UntilAsync(() => server.RstStreamsReceived >= 1,
                "the cancelled stream was never reset towards the server");
        }
    }
}
