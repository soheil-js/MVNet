using System.Diagnostics;
using System.Net;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// The original concurrency suite, preserved test for test. Each entry of the old console runner's table is now
    /// a fact with the same body, the same in-process servers and the same assertions.
    /// </summary>
    public sealed class ConcurrencyTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(120);

        #region HTTP/1.1

        [Fact]
        public Task Http11_20ConcurrentRequestsOnOneSharedClient() => Http1Concurrent(20, 1);

        [Fact]
        public Task Http11_100ConcurrentRequestsOnOneSharedClient() => Http1Concurrent(100, 2);

        [Fact]
        public Task Http11_20ConcurrentRequests5Rounds() => Http1Concurrent(20, 5);

        [Fact]
        public Task Http11_ConcurrentRequestsToMultipleOrigins() => Http1MultipleOrigins();

        [Fact]
        public Task Http11_KeepAliveConnectionReuse() => Http1KeepAliveReuse();

        [Fact]
        public Task Http11_ChunkedAndContentLengthFramingIsPreserved() => Http1Framing();

        #endregion

        #region HTTP/2

        [Fact]
        public Task Http2_20ConcurrentStreamsOnOneSharedClient() => Http2Concurrent(20, 1);

        [Fact]
        public Task Http2_100ConcurrentStreamsOnOneSharedClient() => Http2Concurrent(100, 2);

        [Fact]
        public Task Http2_20ConcurrentStreams3Rounds() => Http2Concurrent(20, 3);

        [Fact]
        public Task Http2_MultiplexedStreamsAreNotSerialized() => Http2NotSerialized();

        [Fact]
        public Task Http2_ConcurrentPostRequestsWithBodies() => Http2ConcurrentPost();

        [Fact]
        public Task Http2_FiftyConcurrentResponsesOf256Kb() => Http2LargeResponses();

        #endregion

        #region Lifecycle

        [Fact]
        public Task Lifecycle_CancelHttp11RequestWhileReading() => Http1CancelWhileReading();

        [Fact]
        public Task Lifecycle_CancelHttp2RequestWhileReading() => Http2CancelWhileReading();

        [Fact]
        public Task Lifecycle_CancelHttp11RequestWhileWriting() => Http1CancelWhileWriting();

        [Fact]
        public Task Lifecycle_CancelHttp2RequestWhileWriting() => Http2CancelWhileWriting();

        [Fact]
        public Task Lifecycle_DisposeClientWhileHttp11RequestsAreActive() => DisposeWhileHttp1RequestsAreActive();

        [Fact]
        public Task Lifecycle_DisposeClientWhileHttp2RequestsAreActive() => DisposeWhileHttp2RequestsAreActive();

        [Fact]
        public Task Lifecycle_FailedHttp11ConnectionIsNotReused() => Http1FailedConnectionIsNotReused();

        [Fact]
        public Task Lifecycle_FailedHttp2ConnectionIsNotReused() => Http2FailedConnectionIsNotReused();

        #endregion

        /// <summary>
        /// The original repro: one shared client, many concurrent requests over TLS with ALPN selecting h2.
        /// Opt-in, because it needs internet access.
        /// </summary>
        [Fact]
        public async Task Network_RealWorldHttp2()
        {
            if (Environment.GetEnvironmentVariable("MVNET_TEST_NETWORK") != "1")
            {
                Assert.Skip("set MVNET_TEST_NETWORK=1 to run the internet test");
            }

            var url = Environment.GetEnvironmentVariable("MVNET_TEST_URL") ?? "https://www.google.com/";
            var concurrency = int.TryParse(Environment.GetEnvironmentVariable("MVNET_TEST_CONCURRENCY"), out var parsed)
                ? parsed
                : 20;
            var version = Environment.GetEnvironmentVariable("MVNET_TEST_VERSION") == "11"
                ? HttpVersion.Version11
                : HttpVersion.Version20;
            var userAgent = Environment.GetEnvironmentVariable("MVNET_TEST_USER_AGENT");

            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromSeconds(30) };
            var stopwatch = Stopwatch.StartNew();
            var failures = 0;

            var tasks = Enumerable.Range(0, concurrency).Select(async i =>
            {
                try
                {
                    var (status, length) = await client.GetAsync(url, version, userAgent: userAgent);
                    TestAssert.Equal(200, status, "status code");
                    TestAssert.True(length > 0, "empty response body");
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failures);
                    Console.WriteLine($"      #{i}: {ex.GetType().Name}: {ex.Message}");
                    throw;
                }
            });

            await Task.WhenAll(tasks).WaitAsync(TestTimeout);
            stopwatch.Stop();

            Console.WriteLine($"      {concurrency} requests in {stopwatch.ElapsedMilliseconds} ms, {failures} failed");
        }

        #region HTTP/1.1 bodies

        private static async Task Http1Concurrent(int concurrency, int rounds)
        {
            await using var server = new Http1TestServer { Delay = TimeSpan.FromMilliseconds(20) };
            using var client = new FetchClient();

            for (int round = 0; round < rounds; round++)
            {
                var tasks = Enumerable.Range(0, concurrency).Select(async i =>
                {
                    int expected = i % 7 + 1;
                    var (status, length) = await client.GetAsync(server.Url($"/bytes/{expected}"), HttpVersion.Version11);
                    TestAssert.Equal(200, status, "status code");
                    TestAssert.Equal(expected, length, "body length");
                });

                await Task.WhenAll(tasks);
            }

            TestAssert.Equal(concurrency * rounds, server.CompletedRequests, "requests that reached the server");
            TestAssert.True(server.MaxConcurrentExchanges > 1,
                $"the requests were not handled concurrently (max {server.MaxConcurrentExchanges})");
        }

        private static async Task Http1MultipleOrigins()
        {
            await using var first = new Http1TestServer { Delay = TimeSpan.FromMilliseconds(20) };
            await using var second = new Http1TestServer { Delay = TimeSpan.FromMilliseconds(20) };
            using var client = new FetchClient();

            var tasks = new List<Task>();

            for (int i = 0; i < 10; i++)
            {
                tasks.Add(CheckAsync(first.Url("/bytes/3")));
                tasks.Add(CheckAsync(second.Url("/bytes/4")));
            }

            await Task.WhenAll(tasks);

            TestAssert.Equal(10, first.CompletedRequests, "requests of the first origin");
            TestAssert.Equal(10, second.CompletedRequests, "requests of the second origin");
            TestAssert.True(first.MaxConcurrentExchanges > 1, "the first origin was serialized");
            TestAssert.True(second.MaxConcurrentExchanges > 1, "the second origin was serialized");

            async Task CheckAsync(string url)
            {
                var (status, _) = await client.GetAsync(url, HttpVersion.Version11);
                TestAssert.Equal(200, status, "status code");
            }
        }

        private static async Task Http1KeepAliveReuse()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();

            for (int i = 0; i < 5; i++)
            {
                var (status, length) =
                    await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11, connection: "keep-alive");

                TestAssert.Equal(200, status, "status code");
                TestAssert.Equal(9, length, "body length");
            }

            TestAssert.Equal(5, server.CompletedRequests, "requests that reached the server");
            TestAssert.Equal(1, server.AcceptedConnections, "the keep-alive connection was not reused");
        }

        private static async Task Http1Framing()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();

            var (status, length) = await client.GetAsync(server.Url("/bytes/1024"), HttpVersion.Version11,
                connection: "keep-alive");
            TestAssert.Equal(200, status, "content-length status");
            TestAssert.Equal(1024, length, "content-length body");

            var (chunkedStatus, chunkedLength) = await client.GetAsync(server.Url("/bytes/777"), HttpVersion.Version11,
                connection: "keep-alive");
            TestAssert.Equal(200, chunkedStatus, "second response status");
            TestAssert.Equal(777, chunkedLength, "second response body");
            TestAssert.Equal(1, server.AcceptedConnections, "the reused connection produced a wrong response");
        }

        #endregion

        #region HTTP/2 bodies

        private static async Task Http2Concurrent(int concurrency, int rounds)
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(30) };
            using var client = new FetchClient();

            for (int round = 0; round < rounds; round++)
            {
                var tasks = Enumerable.Range(0, concurrency).Select(async _ =>
                {
                    var (status, length) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
                    TestAssert.Equal(200, status, "status code");
                    TestAssert.Equal(server.BodySize, length, "body length");
                });

                await Task.WhenAll(tasks);
            }

            TestAssert.Equal(concurrency * rounds, server.CompletedRequests, "streams that reached the server");
            TestAssert.True(server.MaxConcurrentStreams >= Math.Min(concurrency, 10),
                $"the streams were not multiplexed (max {server.MaxConcurrentStreams} at the same time)");
            TestAssert.Equal(1, server.AcceptedConnections, "the requests did not share a single HTTP/2 connection");
        }

        private static async Task Http2LargeResponses()
        {
            // 50 * 256 KB = 12.8 MB over a single connection: this exercises the connection level flow control
            // (WINDOW_UPDATE) of the client and checks that no window is lost.
            await using var server = new Http2TestServer { BodySize = 256 * 1024 };
            using var client = new FetchClient { ReadWriteTimeOut = TimeSpan.FromSeconds(30) };

            var tasks = Enumerable.Range(0, 50).Select(async _ =>
            {
                var (status, length) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
                TestAssert.Equal(200, status, "status code");
                TestAssert.Equal(256 * 1024, length, "body length");
            });

            await Task.WhenAll(tasks);
            TestAssert.Equal(1, server.AcceptedConnections, "connections");
            TestAssert.True(server.MaxConcurrentStreams >= 10, $"the streams were not multiplexed (max {server.MaxConcurrentStreams})");
        }

        private static async Task Http2NotSerialized()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(50) };
            using var client = new FetchClient();

            var stopwatch = Stopwatch.StartNew();

            await Task.WhenAll(Enumerable.Range(0, 20)
                .Select(_ => client.GetAsync(server.Url("/"), HttpVersion.Version20)));

            stopwatch.Stop();

            // Executed one after the other this would need at least 20 * 50 ms.
            TestAssert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(800),
                $"the 20 requests took {stopwatch.ElapsedMilliseconds} ms, so they were serialized");
        }

        private static async Task Http2ConcurrentPost()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(10) };
            using var client = new FetchClient();

            var tasks = Enumerable.Range(0, 20).Select(async i =>
            {
                using var content = new ByteArrayContent(new byte[64 * 1024 + i]);
                var (status, length) = await client.GetAsync(server.Url("/"), HttpVersion.Version20, content: content);
                TestAssert.Equal(200, status, "status code");
                TestAssert.Equal(server.BodySize, length, "body length");
            });

            await Task.WhenAll(tasks);

            TestAssert.Equal(20, server.CompletedRequests, "streams that reached the server");
            TestAssert.Equal(1, server.AcceptedConnections, "the POST requests did not share a single connection");
        }

        #endregion

        #region Lifecycle bodies

        private static async Task Http1CancelWhileReading()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/slow/5000"), HttpVersion.Version11, cancellation.Token));

            var (status, _) = await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            TestAssert.Equal(200, status, "the client is unusable after a cancelled read");
        }

        private static async Task Http2CancelWhileReading()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(1000) };
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20, cancellation.Token));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, status, "the connection is unusable after a cancelled stream");
        }

        private static async Task Http1CancelWhileWriting()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            using var content = new ByteArrayContent(new byte[8 * 1024 * 1024]);

            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/stall"), HttpVersion.Version11, cancellation.Token, content: content));

            var (status, _) = await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            TestAssert.Equal(200, status, "the client is unusable after a cancelled write");
        }

        private static async Task Http2CancelWhileWriting()
        {
            // The window is never widened and the server answers only a complete body: the client can send 65535 bytes
            // and then has to wait, so the write is still pending when the token is cancelled. (A server that answers
            // before the body is sent ends the upload instead, which is the other case covered by
            // Http2FaultTests.RstStreamWhileTheUploadWaitsForFlowControl.)
            await using var server = new Http2TestServer { FlowControlUpdates = false, RespondAfterEndStream = true };
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            using var content = new ByteArrayContent(new byte[4 * 1024 * 1024]);

            await TestAssert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20, cancellation.Token, content: content));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, status, "the connection is unusable after a cancelled write");
        }

        private static async Task DisposeWhileHttp1RequestsAreActive()
        {
            await using var server = new Http1TestServer { Delay = TimeSpan.FromMilliseconds(500) };
            var client = new FetchClient();

            var tasks = Enumerable.Range(0, 10)
                .Select(_ => client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11))
                .ToArray();

            await Task.Delay(100);
            client.Dispose();

            await TestAssert.CompletesWithoutHanging(tasks, TimeSpan.FromSeconds(5),
                "the requests never completed after the client was disposed");

            using var other = new FetchClient();
            var (status, _) = await other.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            TestAssert.Equal(200, status, "a new client cannot work after the previous one was disposed");
        }

        private static async Task DisposeWhileHttp2RequestsAreActive()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(500) };
            var client = new FetchClient();

            var tasks = Enumerable.Range(0, 10)
                .Select(_ => client.GetAsync(server.Url("/"), HttpVersion.Version20))
                .ToArray();

            await Task.Delay(100);
            client.Dispose();

            await TestAssert.CompletesWithoutHanging(tasks, TimeSpan.FromSeconds(5),
                "the requests never completed after the client was disposed");

            using var other = new FetchClient();
            var (status, _) = await other.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, status, "a new client cannot work after the previous one was disposed");
        }

        private static async Task Http1FailedConnectionIsNotReused()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();

            server.FailNextConnection = true;

            await TestAssert.ThrowsAnyAsync<Exception>(async () =>
                await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11));

            var (status, length) = await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            TestAssert.Equal(200, status, "the client is unusable after a failed connection");
            TestAssert.Equal(3, length, "body length");
        }

        private static async Task Http2FailedConnectionIsNotReused()
        {
            await using var server = new Http2TestServer();
            using var client = new FetchClient();

            server.FailNextConnection = true;

            await TestAssert.ThrowsAnyAsync<Exception>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, status, "the client is unusable after a failed connection");
        }

        #endregion
    }
}
