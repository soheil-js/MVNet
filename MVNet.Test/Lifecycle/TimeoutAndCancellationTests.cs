using System.Diagnostics;
using System.Net;
using Xunit;

namespace MVNet.Test.Lifecycle
{
    /// <summary>
    /// Time limits and cancellation. The contract: a timeout is always a <see cref="TimeoutException"/>, the caller's
    /// own <see cref="CancellationToken"/> is always an <see cref="OperationCanceledException"/>, a slow but live
    /// peer is never cut off by the inactivity timeout, timeouts are not retried, and a failed request never leaves a
    /// socket behind.
    /// </summary>
    public sealed class TimeoutAndCancellationTests
    {
        private static HttpRequest NewRequest(string url, Version version)
            => new(url) { Version = version };

        // ---- inactivity timeout -------------------------------------------------------------------------------

        [Fact]
        public async Task Http11_AStalledResponse_TimesOut_AndTheClientRecovers()
        {
            await using var server = new Http1TestServer { StallBeforeResponse = true };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromMilliseconds(400) };
            using var stalled = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);

            await Assert.ThrowsAsync<TimeoutException>(async () => await client.SendAsync(stalled));

            server.StallBeforeResponse = false;

            using var next = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);
            using var response = await client.SendAsync(next).WithinAsync("the client stayed broken after a timeout");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(2, server.AcceptedConnections); // the connection that timed out is never reused
        }

        [Fact]
        public async Task Http2_AStalledResponse_TimesOut_AndTheClientRecovers()
        {
            await using var server = new Http2TestServer { StallResponses = true };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromMilliseconds(400) };
            using var stalled = NewRequest(server.Url("/"), HttpVersion.Version20);

            await Assert.ThrowsAsync<TimeoutException>(async () => await client.SendAsync(stalled));

            server.StallResponses = false;

            using var next = NewRequest(server.Url("/"), HttpVersion.Version20);
            using var response = await client.SendAsync(next).WithinAsync("the client stayed broken after a timeout");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public async Task Http11_ASlowButLiveBody_IsNotCutOffByTheInactivityTimeout()
        {
            // The whole response takes far longer than the 300 ms timeout, but the peer never goes silent for 300 ms.
            await using var server = new Http1TestServer
            {
                BodySize = 20,
                WriteChunkSize = 1,
                WriteChunkDelay = TimeSpan.FromMilliseconds(20)
            };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromMilliseconds(300) };
            using var request = NewRequest(server.Url("/bytes/20"), HttpVersion.Version11);

            var watch = Stopwatch.StartNew();
            using var response = await client.SendAsync(request).WithinAsync("slow download hung");

            Assert.Equal(20, (await response.Content.ReadAsByteArrayAsync()).Length);
            Assert.True(watch.Elapsed > TimeSpan.FromMilliseconds(600), "the test did not exercise a slow transfer");
        }

        [Fact]
        public async Task Http2_ASlowButLiveFrame_IsNotCutOffByTheInactivityTimeout()
        {
            // Every byte of the server is written alone, 25 ms apart. A single HEADERS frame (~30 bytes) therefore
            // needs far longer than the 400 ms timeout to arrive, yet bytes keep coming, so the stream is alive.
            // Regression: progress used to be reported once per complete frame, which timed such a stream out.
            await using var server = new Http2TestServer
            {
                BodySize = 6,
                WriteChunkSize = 1,
                WriteChunkDelay = TimeSpan.FromMilliseconds(25)
            };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromMilliseconds(400) };
            using var request = NewRequest(server.Url("/"), HttpVersion.Version20);

            var watch = Stopwatch.StartNew();
            using var response = await client.SendAsync(request).WithinAsync("slow download hung");

            Assert.Equal(6, (await response.Content.ReadAsByteArrayAsync()).Length);
            Assert.True(watch.Elapsed > TimeSpan.FromMilliseconds(800), "the test did not exercise a slow transfer");
        }

        [Fact]
        public async Task ATlsHandshakeThatNeverAnswers_IsBoundedByTheConnectTimeout()
        {
            await using var server = new StalledServer();
            using var client = new FetchClient { ConnectTimeout = TimeSpan.FromMilliseconds(500) };
            using var request = NewRequest($"https://127.0.0.1:{server.Port}/", HttpVersion.Version11);

            var watch = Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<TimeoutException>(async () => await client.SendAsync(request)
                .WithinAsync("the handshake was not bounded by ConnectTimeout"));

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task ATimeout_IsNotRetried()
        {
            await using var server = new RecordingHttp1Server();
            server.CancellableHandler = async (_, peerGone) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20), peerGone);
                return ServerReply.Ok("late");
            };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromMilliseconds(300) };
            using var request = NewRequest(server.Url(), HttpVersion.Version11);

            await Assert.ThrowsAsync<TimeoutException>(async () => await client.SendAsync(request));

            Assert.Equal(1, server.Requests.Count);
        }

        [Fact]
        public async Task ManyTimeouts_DoNotLeaveSocketsBehind()
        {
            await using var server = new RecordingHttp1Server();
            server.CancellableHandler = async (_, peerGone) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20), peerGone);
                return ServerReply.Ok("late");
            };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromMilliseconds(300) };

            await Task.WhenAll(Enumerable.Range(0, 15).Select(async _ =>
            {
                using var request = NewRequest(server.Url(), HttpVersion.Version11);
                await Assert.ThrowsAsync<TimeoutException>(async () => await client.SendAsync(request));
            })).WithinAsync("timeouts hung");

            await TestSupport.UntilAsync(() => server.ActiveConnections == 0,
                $"{server.ActiveConnections} sockets were left open after the requests timed out");
        }

        // ---- overall deadline ---------------------------------------------------------------------------------

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task RequestTimeout_IsAnOverallDeadline_ForASlowResponse(int major)
        {
            var version = major == 1 ? HttpVersion.Version11 : HttpVersion.Version20;
            string url;
            IAsyncDisposable server;

            if (major == 1)
            {
                var http1 = new Http1TestServer { Delay = TimeSpan.FromSeconds(4) };
                url = http1.Url("/bytes/5");
                server = http1;
            }
            else
            {
                var http2 = new Http2TestServer { Delay = TimeSpan.FromSeconds(4) };
                url = http2.Url("/");
                server = http2;
            }

            await using (server)
            {
                using var client = new FetchClient { RequestTimeout = TimeSpan.FromMilliseconds(500) };
                using var request = NewRequest(url, version);

                var watch = Stopwatch.StartNew();

                await Assert.ThrowsAnyAsync<TimeoutException>(async () => await client.SendAsync(request)
                    .WithinAsync("the deadline did not fire"));

                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), "the deadline fired far too late");
            }
        }

        // ---- caller cancellation ------------------------------------------------------------------------------

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task CallerCancellation_IsNotReportedAsATimeout(int major)
        {
            var version = major == 1 ? HttpVersion.Version11 : HttpVersion.Version20;
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            using var client = new FetchClient();

            if (major == 1)
            {
                await using var server = new Http1TestServer { Delay = TimeSpan.FromSeconds(10) };
                using var request = NewRequest(server.Url("/bytes/5"), version);

                // TimeoutException does not derive from OperationCanceledException, so catching the latter proves
                // that the caller's cancellation was not reported as a timeout.
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    async () => await client.SendAsync(request, cts.Token));
            }
            else
            {
                await using var server = new Http2TestServer { Delay = TimeSpan.FromSeconds(10) };
                using var request = NewRequest(server.Url("/"), version);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    async () => await client.SendAsync(request, cts.Token));
            }
        }

        [Fact]
        public async Task RequestTimeout_DoesNotReplaceTheCallersCancellation()
        {
            await using var server = new Http1TestServer { Delay = TimeSpan.FromSeconds(10) };
            using var client = new FetchClient { RequestTimeout = TimeSpan.FromSeconds(30) };
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            using var request = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await client.SendAsync(request, cts.Token));
        }

        [Fact]
        public async Task AnAlreadyCancelledToken_FailsImmediately_WithoutTouchingTheNetwork()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            using var request = NewRequest(server.Url(), HttpVersion.Version11);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await client.SendAsync(request, cts.Token));

            Assert.Equal(0, server.Requests.Count);
            Assert.Equal(0, server.AcceptedConnections);
        }

        [Fact]
        public async Task CancellingDuringAnHttp11Download_ClosesTheSocket()
        {
            await using var server = new RecordingHttp1Server();
            server.CancellableHandler = async (_, peerGone) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20), peerGone);
                return ServerReply.Ok("late");
            };
            using var client = new FetchClient();
            using var cts = new CancellationTokenSource();
            using var request = NewRequest(server.Url(), HttpVersion.Version11);

            var pending = client.SendAsync(request, cts.Token);

            await TestSupport.UntilAsync(() => server.Requests.Count == 1, "the request never arrived");
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            await TestSupport.UntilAsync(() => server.ActiveConnections == 0, "the socket stayed open after the cancellation");
        }
    }
}
