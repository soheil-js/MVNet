using System.Diagnostics;
using System.Net;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// The three timeouts of <see cref="FetchClient"/> have distinct semantics and are shared by both protocols:
    /// <list type="bullet">
    /// <item><description><see cref="FetchClient.ConnectTimeout"/> bounds the whole establishment (TCP, proxy handshake, TLS).</description></item>
    /// <item><description><see cref="FetchClient.ReadWriteTimeOut"/> is an inactivity timeout, never a deadline for the response.</description></item>
    /// <item><description><see cref="FetchClient.RequestTimeout"/> is the optional overall deadline.</description></item>
    /// </list>
    /// A timeout is always a <see cref="TimeoutException"/> and the caller's <see cref="CancellationToken"/> always
    /// stays an <see cref="OperationCanceledException"/>, which is what these tests assert.
    /// </summary>
    public sealed class TimeoutTests
    {
        /// <summary>
        /// Short enough to keep the suite fast, long enough that a slow CI machine still delivers the drip of the
        /// "no timeout while data keeps flowing" tests well inside it.
        /// </summary>
        private static readonly TimeSpan Inactivity = TimeSpan.FromMilliseconds(400);

        private static readonly TimeSpan Drip = TimeSpan.FromMilliseconds(60);

        /// <summary>
        /// How long a bounded wait may take before the test calls it a hang. It is far above the configured timeouts
        /// so that a slow machine does not turn into a false failure.
        /// </summary>
        private static readonly TimeSpan UpperBound = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task Http11_StalledHeaders_TimeOutAndTheConnectionIsNotReused()
        {
            await using var server = new Http1TestServer { StallBeforeResponse = true };
            using var client = new FetchClient { ReadWriteTimeOut = Inactivity };

            var stopwatch = Stopwatch.StartNew();

            await TestAssert.ThrowsAnyAsync<TimeoutException>(async () =>
                await client.GetAsync(server.Url("/bytes/5"), HttpVersion.Version11));

            stopwatch.Stop();

            TestAssert.True(stopwatch.Elapsed < UpperBound,
                $"a stalled HTTP/1.1 header block was not bounded by the inactivity timeout (took {stopwatch.Elapsed})");

            // Requirement: a connection that timed out is not reusable. The next request has to open its own.
            server.StallBeforeResponse = false;

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/bytes/6")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code of the request that follows the timeout");
            TestAssert.Equal(6, body.Length, "body length of the request that follows the timeout");
            TestAssert.Equal(2, server.AcceptedConnections, "the timed-out connection was reused");
        }

        [Fact]
        public async Task Http2_StalledHeaders_TimeOutAndNoNewStreamIsPutOnTheConnection()
        {
            await using var server = new Http2TestServer { StallResponses = true };
            using var client = new FetchClient { ReadWriteTimeOut = Inactivity };

            var stopwatch = Stopwatch.StartNew();

            await TestAssert.ThrowsAnyAsync<TimeoutException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20));

            stopwatch.Stop();

            TestAssert.True(stopwatch.Elapsed < UpperBound,
                $"a stalled HTTP/2 response was not bounded by the inactivity timeout (took {stopwatch.Elapsed})");

            // The connection stopped making progress, so the pool must not select it again: the next request needs a
            // new connection even though the old one is still open on the server side.
            server.StallResponses = false;

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

            TestAssert.Equal(200, status, "status code of the request that follows the timeout");
            TestAssert.True(server.AcceptedConnections >= 2,
                $"the unresponsive connection was reused (connections: {server.AcceptedConnections})");
        }

        [Fact]
        public async Task Http11_SlowDripBody_IsNotInterruptedByTheInactivityTimeout()
        {
            await using var server = new Http1TestServer
            {
                BodySize = 32,
                WriteChunkSize = 8,
                WriteChunkDelay = Drip
            };

            using var client = new FetchClient { ReadWriteTimeOut = Inactivity };

            var stopwatch = Stopwatch.StartNew();
            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/bytes/32")), HttpVersion.Version11);
            stopwatch.Stop();

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(32, body.Length, "body length");
            TestAssert.True(stopwatch.Elapsed > Inactivity,
                "the response has to take longer than the inactivity timeout to prove that the timeout is not a deadline " +
                $"(took {stopwatch.Elapsed})");
        }

        [Fact]
        public async Task Http2_SlowDripBody_IsNotInterruptedByTheInactivityTimeout()
        {
            await using var server = new Http2TestServer
            {
                BodySize = 32,
                WriteChunkSize = 8,
                WriteChunkDelay = Drip
            };

            using var client = new FetchClient { ReadWriteTimeOut = Inactivity };

            var stopwatch = Stopwatch.StartNew();
            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version20);
            stopwatch.Stop();

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(32, body.Length, "body length");
            TestAssert.True(stopwatch.Elapsed > Inactivity,
                "the response has to take longer than the inactivity timeout to prove that the timeout is not a deadline " +
                $"(took {stopwatch.Elapsed})");
        }

        [Fact]
        public async Task StalledTlsHandshake_IsBoundedByTheConnectTimeout()
        {
            await using var server = new StalledServer();
            using var client = new FetchClient
            {
                ConnectTimeout = Inactivity,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };

            var stopwatch = Stopwatch.StartNew();

            await TestAssert.ThrowsAnyAsync<TimeoutException>(async () =>
                await client.GetAsync($"https://127.0.0.1:{server.Port}/", HttpVersion.Version11));

            stopwatch.Stop();

            TestAssert.True(stopwatch.Elapsed < UpperBound,
                $"a stalled TLS handshake was not bounded by the connect timeout (took {stopwatch.Elapsed})");
            TestAssert.True(server.AcceptedConnections >= 1, "the client never reached the server");
        }

        [Fact]
        public async Task StalledProxyConnect_IsBoundedByTheConnectTimeout()
        {
            await using var target = new Http1TestServer();
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect) { StallHandshake = true };

            using var client = new FetchClient(ProxyClient.Parse(proxy.Url)) { ConnectTimeout = Inactivity };

            var stopwatch = Stopwatch.StartNew();

            await TestAssert.ThrowsAnyAsync<TimeoutException>(async () =>
                await client.GetAsync(target.Url("/bytes/5"), HttpVersion.Version11));

            stopwatch.Stop();

            TestAssert.True(stopwatch.Elapsed < UpperBound,
                $"a stalled proxy CONNECT was not bounded by the connect timeout (took {stopwatch.Elapsed})");
            TestAssert.Equal(1, proxy.AcceptedConnections, "connections to the proxy");
        }

        [Fact]
        public async Task CallerCancellation_IsNotReportedAsATimeout()
        {
            await using var server = new Http1TestServer { StallBeforeResponse = true };

            // Every timeout is explicitly disabled, so only the caller's token can end the wait.
            using var client = new FetchClient
            {
                ConnectTimeout = Timeout.InfiniteTimeSpan,
                ReadWriteTimeOut = Timeout.InfiniteTimeSpan,
                RequestTimeout = Timeout.InfiniteTimeSpan
            };

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            // TimeoutException does not derive from OperationCanceledException, so catching the latter proves the
            // caller's cancellation is what ended the wait.
            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/bytes/5"), HttpVersion.Version11, cancellation.Token));
        }

        [Fact]
        public async Task Http2CallerCancellation_IsNotReportedAsATimeout()
        {
            await using var server = new Http2TestServer { StallResponses = true };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromSeconds(30) };
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20, cancellation.Token));
        }

        [Fact]
        public async Task RequestTimeout_IsAnOverallDeadlineForASlowResponse()
        {
            await using var server = new Http1TestServer
            {
                BodySize = 32,
                WriteChunkSize = 8,
                WriteChunkDelay = Drip
            };

            // No inactivity timeout at all: only the deadline can end this request, which is exactly the difference
            // between the two settings.
            using var client = new FetchClient
            {
                ReadWriteTimeOut = Timeout.InfiniteTimeSpan,
                RequestTimeout = Inactivity
            };

            var stopwatch = Stopwatch.StartNew();

            await TestAssert.ThrowsAnyAsync<TimeoutException>(async () =>
                await client.SendAndReadAsync(new Uri(server.Url("/bytes/32")), HttpVersion.Version11));

            stopwatch.Stop();

            TestAssert.True(stopwatch.Elapsed < UpperBound,
                $"the overall request deadline did not end a slow response (took {stopwatch.Elapsed})");
        }

        [Fact]
        public async Task Http2StalledUpload_TimeOutAndTheConnectionStaysUsable()
        {
            // The server answers only a complete request body and never widens the flow control window, so the client
            // sends its 65535 initial bytes and then has no credit left: the upload stalls, not the response.
            await using var server = new Http2TestServer
            {
                FlowControlUpdates = false,
                RespondAfterEndStream = true
            };

            using var client = new FetchClient { ReadWriteTimeOut = Inactivity };
            using var content = new ByteArrayContent(new byte[4 * 1024 * 1024]);

            var stopwatch = Stopwatch.StartNew();
            var request = client.GetAsync(server.Url("/"), HttpVersion.Version20, content: content);

            // The bound turns a hang into a failure instead of blocking the suite, and it is checked before the
            // exception type (a System.TimeoutException from the bound itself would otherwise look like a success).
            var completed = await Task.WhenAny(request, Task.Delay(UpperBound));

            stopwatch.Stop();

            TestAssert.True(ReferenceEquals(completed, request),
                $"a stalled HTTP/2 upload was not bounded by the inactivity timeout (still pending after {stopwatch.Elapsed})");

            await TestAssert.ThrowsAnyAsync<TimeoutException>(() => request);

            TestAssert.True(stopwatch.Elapsed >= Inactivity,
                "the upload was failed before a whole inactivity period elapsed without progress " +
                $"(took {stopwatch.Elapsed})");

            // The upload timed out, the stream was reset, but the connection itself is still valid (no frame was cut
            // in the middle), so the pool has to keep it.
            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

            TestAssert.Equal(200, status, "status code of the request that follows the stalled upload");
            TestAssert.Equal(1, server.AcceptedConnections, "the connection was replaced after a stalled upload");
        }

        [Fact]
        public async Task Http2CallerCancellationDuringABlockedUpload_IsNotReportedAsATimeout()
        {
            await using var server = new Http2TestServer
            {
                FlowControlUpdates = false,
                RespondAfterEndStream = true
            };

            // Only the caller's token can end this upload: the inactivity timeout is 30 s.
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromSeconds(30) };
            using var content = new ByteArrayContent(new byte[4 * 1024 * 1024]);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            var stopwatch = Stopwatch.StartNew();

            // TimeoutException does not derive from OperationCanceledException, so catching the latter proves that the
            // caller's token ended the blocked upload.
            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20, cancellation.Token, content: content));

            stopwatch.Stop();

            TestAssert.True(stopwatch.Elapsed < UpperBound,
                $"a blocked upload ignored the caller's cancellation (took {stopwatch.Elapsed})");

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

            TestAssert.Equal(200, status, "status code of the request that follows the cancelled upload");
            TestAssert.Equal(1, server.AcceptedConnections, "the connection was replaced after a cancelled upload");
        }

        [Fact]
        public async Task RequestTimeout_DoesNotReplaceTheCallersCancellation()
        {
            await using var server = new Http1TestServer { StallBeforeResponse = true };

            using var client = new FetchClient
            {
                ReadWriteTimeOut = Timeout.InfiniteTimeSpan,
                RequestTimeout = TimeSpan.FromSeconds(30)
            };

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/bytes/5"), HttpVersion.Version11, cancellation.Token));
        }
    }
}
