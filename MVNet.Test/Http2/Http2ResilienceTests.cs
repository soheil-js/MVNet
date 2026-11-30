using System.Net;
using System.Text;
using MVNet.Protocols.Http2;
using Xunit;

namespace MVNet.Test.Http2
{
    /// <summary>
    /// How the HTTP/2 client behaves when the server sheds load (GOAWAY, including the ENHANCE_YOUR_CALM pattern that
    /// large frontends use), resets streams, breaks the protocol or drops the connection. The guiding rules: a request
    /// the server never processed is repeated on a new connection, an idempotent request that was in flight may be
    /// repeated, and a request that may already have been executed (a POST) is never executed twice.
    /// </summary>
    public sealed class Http2ResilienceTests
    {
        private static HttpRequest NewRequest(string url, HttpMethod? method = null, HttpContent? content = null)
            => new(url)
            {
                Version = HttpVersion.Version20,
                Method = method ?? (content == null ? HttpMethod.Get : HttpMethod.Post),
                Content = content
            };

        private static async Task<string> BodyOfAsync(FetchClient client, HttpRequest request)
        {
            using var response = await client.SendAsync(request).WithinAsync("the HTTP/2 request did not complete");

            return await response.Content.ReadAsStringAsync();
        }

        private static RecordingHttp2Server SheddingServer(int accepted, bool closeAfter = false, uint errorCode = 11)
        {
            var server = new RecordingHttp2Server
            {
                GoAwayAfterAccepting = accepted,
                GoAwayConnectionLimit = 1,
                GoAwayErrorCode = errorCode,
                CloseAfterGoAway = closeAfter
            };

            // The streams must still be open when the GOAWAY arrives, like in a real burst.
            server.AsyncHandler = async request =>
            {
                await Task.Delay(300);
                return H2Reply.Ok(request.Path!);
            };

            return server;
        }

        // ---- GOAWAY ---------------------------------------------------------------------------------------------

        [Fact]
        public async Task GoAway_WithRetriesOff_ReportsEveryUnprocessedStreamAsARetryableError()
        {
            await using var server = SheddingServer(accepted: 4);
            using var client = new FetchClient { MaxAutomaticRetries = 0 };

            var outcomes = await Task.WhenAll(Enumerable.Range(0, 14).Select(async i =>
            {
                try
                {
                    using var request = NewRequest(server.Url($"/burst/{i}"));
                    return (Body: await BodyOfAsync(client, request), Error: (Exception?)null);
                }
                catch (Exception ex)
                {
                    return (Body: null, Error: ex);
                }
            })).WithinAsync("a GOAWAY left requests hanging");

            var failures = outcomes.Where(o => o.Error != null).Select(o => o.Error!).ToList();

            Assert.True(outcomes.Count(o => o.Error == null) >= 4, "the streams the server accepted must complete");
            Assert.True(failures.Count >= 1, "streams above the last stream id were never processed and must fail");

            foreach (var failure in failures)
            {
                var error = Assert.IsType<Http2Exception>(failure);

                Assert.True(error.IsRetryable, "a stream the server never processed is safe to repeat");
                Assert.True(!error.IsConnectionError);
                Assert.Contains("GOAWAY", error.Message);
            }

            Assert.Contains(failures, f => ((Http2Exception)f).ErrorCode == Http2ErrorCode.EnhanceYourCalm);
        }

        [Theory]
        [InlineData(11u)]
        [InlineData(0u)]
        public async Task GoAway_WithDefaultRetries_EveryRequestEventuallySucceeds(uint errorCode)
        {
            await using var server = SheddingServer(accepted: 4, errorCode: errorCode);
            using var client = new FetchClient();

            var bodies = await Task.WhenAll(Enumerable.Range(0, 14).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/burst/{i}"));

                return await BodyOfAsync(client, request);
            })).WithinAsync("requests were lost after the GOAWAY");

            Assert.Equal(Enumerable.Range(0, 14).Select(i => $"/burst/{i}").ToArray(), bodies);
            Assert.True(server.AcceptedConnections >= 2, "the unprocessed requests must move to a new connection");
        }

        [Fact]
        public async Task GoAwayFollowedByAClose_IdempotentRequestsRecoverOnANewConnection()
        {
            // This is the pattern of the incident that motivated the retry logic: the server answers a burst with
            // GOAWAY(ENHANCE_YOUR_CALM) and drops the connection while streams are still in flight.
            await using var server = SheddingServer(accepted: 5, closeAfter: true);
            using var client = new FetchClient();

            var bodies = await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/get/{i}"));

                return await BodyOfAsync(client, request);
            })).WithinAsync("requests hung after the server dropped the connection");

            Assert.Equal(Enumerable.Range(0, 16).Select(i => $"/get/{i}").ToArray(), bodies);
            Assert.True(server.AcceptedConnections >= 2);
        }

        [Fact]
        public async Task GoAwayFollowedByAClose_APostIsNeverExecutedTwice()
        {
            await using var server = SheddingServer(accepted: 3, closeAfter: true);
            using var client = new FetchClient();

            var outcomes = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
            {
                try
                {
                    using var request = NewRequest(server.Url("/pay"), content: new StringContent($"payment-{i}"));
                    using var response = await client.SendAsync(request);

                    return (Index: i, Error: (Exception?)null);
                }
                catch (Exception ex)
                {
                    return (Index: i, Error: ex);
                }
            })).WithinAsync("POST requests hung after the connection was dropped");

            var executed = server.Requests.GroupBy(r => r.BodyText).ToList();

            Assert.True(executed.All(g => g.Count() == 1),
                "a POST that may already have been processed was sent a second time: " +
                string.Join(", ", executed.Where(g => g.Count() > 1).Select(g => g.Key)));

            foreach (var outcome in outcomes.Where(o => o.Error != null))
            {
                Assert.True(outcome.Error is IOException or Http2Exception,
                    $"unexpected failure type {outcome.Error!.GetType().Name}");
            }

            Assert.True(outcomes.Count(o => o.Error == null) >= 3,
                "the POSTs that were never processed must be retried and succeed");
        }

        [Fact]
        public async Task ASequentialRequest_SentJustBeforeTheGoAway_MovesToANewConnection()
        {
            await using var server = new RecordingHttp2Server { GoAwayAfterAccepting = 1, GoAwayConnectionLimit = 1 };
            using var client = new FetchClient();

            using var first = NewRequest(server.Url("/first"));
            Assert.Equal("GET /first", await BodyOfAsync(client, first));

            // The server is about to shed load: this request lands on the old connection, is refused with GOAWAY
            // and has to be repeated on a new one without the caller noticing.
            using var second = NewRequest(server.Url("/second"));
            Assert.Equal("GET /second", await BodyOfAsync(client, second));

            Assert.Equal(2, server.AcceptedConnections);
        }

        // ---- RST_STREAM -----------------------------------------------------------------------------------------

        [Fact]
        public async Task AResetStream_FailsOnlyThatRequest_AndTheConnectionStaysUsable()
        {
            await using var server = new RecordingHttp2Server(request => request.Path == "/reset"
                ? new H2Reply { ResetWith = (uint)Http2ErrorCode.Cancel }
                : H2Reply.Ok(request.Path!));
            using var client = new FetchClient();

            using var bad = NewRequest(server.Url("/reset"));
            var error = await Assert.ThrowsAsync<Http2Exception>(async () => await client.SendAsync(bad));

            Assert.Equal(Http2ErrorCode.Cancel, error.ErrorCode);
            Assert.True(!error.IsConnectionError);
            Assert.True(!error.IsRetryable, "CANCEL means the server did not want the request: it is not repeated");

            for (int i = 0; i < 5; i++)
            {
                using var good = NewRequest(server.Url($"/ok/{i}"));
                Assert.Equal($"/ok/{i}", await BodyOfAsync(client, good));
            }

            Assert.Equal(1, server.AcceptedConnections);
            Assert.Equal(1, server.Requests.Count(r => r.Path == "/reset"));
        }

        [Fact]
        public async Task ARefusedStream_IsRepeatedAutomatically()
        {
            int attempts = 0;
            await using var server = new RecordingHttp2Server(request =>
                Interlocked.Increment(ref attempts) == 1
                    ? new H2Reply { ResetWith = (uint)Http2ErrorCode.RefusedStream }
                    : H2Reply.Ok("accepted on the second try"));
            using var client = new FetchClient();

            using var request = NewRequest(server.Url());

            Assert.Equal("accepted on the second try", await BodyOfAsync(client, request));
            Assert.Equal(2, server.Requests.Count);
        }

        [Fact]
        public async Task ARefusedStream_WithRetriesOff_IsReportedAsRetryable()
        {
            await using var server = new RecordingHttp2Server(_ => new H2Reply { ResetWith = (uint)Http2ErrorCode.RefusedStream });
            using var client = new FetchClient { MaxAutomaticRetries = 0 };
            using var request = NewRequest(server.Url());

            var error = await Assert.ThrowsAsync<Http2Exception>(async () => await client.SendAsync(request));

            Assert.Equal(Http2ErrorCode.RefusedStream, error.ErrorCode);
            Assert.True(error.IsRetryable);
        }

        [Fact]
        public async Task ARefusedStream_ThatKeepsBeingRefused_StopsAfterTheConfiguredRetries()
        {
            await using var server = new RecordingHttp2Server(_ => new H2Reply { ResetWith = (uint)Http2ErrorCode.RefusedStream });
            using var client = new FetchClient { MaxAutomaticRetries = 2 };
            using var request = NewRequest(server.Url());

            await Assert.ThrowsAsync<Http2Exception>(async () => await client.SendAsync(request));

            Assert.Equal(3, server.Requests.Count);
        }

        // ---- dropped connections --------------------------------------------------------------------------------

        [Fact]
        public async Task AConnectionThatDiesDuringTheHandshake_IsRetriedForAGet()
        {
            await using var server = new Http2TestServer { FailNextConnection = true };
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/"));

            using var response = await client.SendAsync(request).WithinAsync("the retry hung");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, server.AcceptedConnections);
        }

        [Fact]
        public async Task AConnectionThatDiesDuringTheHandshake_IsNotRetriedForAPost()
        {
            await using var server = new Http2TestServer { FailNextConnection = true };
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/"), content: new StringContent("once"));

            await Assert.ThrowsAnyAsync<IOException>(async () => await client.SendAsync(request));

            // The failure must not poison the client: the next request opens a healthy connection.
            using var next = NewRequest(server.Url("/"), content: new StringContent("again"));
            using var response = await client.SendAsync(next).WithinAsync("the client stayed broken");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        // ---- protocol violations by the server --------------------------------------------------------------------

        [Theory]
        [InlineData(Http2ServerFault.DataBeforeHeaders)]
        [InlineData(Http2ServerFault.ContinuationWithoutHeaders)]
        [InlineData(Http2ServerFault.PingWithBadLength)]
        [InlineData(Http2ServerFault.OversizedDataFrame)]
        [InlineData(Http2ServerFault.DataOnIdleStream)]
        public async Task AProtocolViolation_FailsTheRequest_AndTheSameClientRecovers(Http2ServerFault fault)
        {
            await using var server = new Http2TestServer { Fault = fault };
            using var client = new FetchClient();
            using var broken = NewRequest(server.Url("/"));

            await Assert.ThrowsAnyAsync<Exception>(async () => await client.SendAsync(broken));

            using var next = NewRequest(server.Url("/"));
            using var response = await client.SendAsync(next).WithinAsync("the pool kept the broken connection");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public async Task ADataFrameOnIdleStream_IsAConnectionError()
        {
            await using var server = new Http2TestServer { Fault = Http2ServerFault.DataOnIdleStream };
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/"));

            var error = await Assert.ThrowsAsync<Http2Exception>(async () => await client.SendAsync(request));

            Assert.Equal(Http2ErrorCode.ProtocolError, error.ErrorCode);
            Assert.True(error.IsConnectionError);
            Assert.True(!error.IsRetryable, "a protocol violation repeats itself, so it must not be retried");
        }

        [Fact]
        public async Task AnUnknownFrameType_IsIgnored_AsTheRfcDemands()
        {
            await using var server = new Http2TestServer { Fault = Http2ServerFault.UnknownFrameType };
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/"));

            using var response = await client.SendAsync(request).WithinAsync("unknown frame stalled the client");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, server.AcceptedConnections);
        }

        [Fact]
        public async Task ADataFrameOnAClosedStream_DoesNotBreakTheConnection()
        {
            await using var server = new Http2TestServer();
            using var client = new FetchClient();

            using (var warmup = NewRequest(server.Url("/")))
            {
                (await client.SendAsync(warmup)).Dispose();
            }

            server.Fault = Http2ServerFault.DataOnClosedStream;

            using var trigger = NewRequest(server.Url("/"));
            using var response = await client.SendAsync(trigger).WithinAsync("late DATA stalled the client");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, server.AcceptedConnections);
        }

        [Fact]
        public async Task AStreamLevelWindowUpdateError_FailsOnlyThatStream()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(100) };
            using var client = new FetchClient();
            server.Fault = Http2ServerFault.StreamWindowUpdateZero;

            var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
            {
                try
                {
                    using var request = NewRequest(server.Url("/"));
                    using var response = await client.SendAsync(request);

                    return (Ok: true, Error: (Http2Exception?)null);
                }
                catch (Http2Exception ex)
                {
                    return (Ok: false, Error: ex);
                }
            })).WithinAsync("a stream error hung the connection");

            Assert.Equal(1, outcomes.Count(o => o.Ok));
            var error = outcomes.Single(o => !o.Ok).Error!;

            Assert.True(!error.IsConnectionError);
            Assert.True(error.StreamId != 0);
            Assert.Equal(1, server.AcceptedConnections);
        }
    }
}
