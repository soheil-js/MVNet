using System.Diagnostics;
using System.Net;

namespace MVNet.Test
{
    /// <summary>
    /// The concurrency tests of MVNet. Every test uses a real socket, a real shared <see cref="FetchClient"/> and
    /// an in-process server, so the tests are deterministic and do not need internet access.
    /// </summary>
    internal static class ConcurrencyTests
    {
        public static (string Name, Func<Task> Run)[] All() =>
        [
            ("HTTP/1.1: 20 concurrent requests on one shared client", () => Http1Concurrent(20, 1)),
            ("HTTP/1.1: 100 concurrent requests on one shared client", () => Http1Concurrent(100, 2)),
            ("HTTP/1.1: 20 concurrent requests, 5 rounds", () => Http1Concurrent(20, 5)),
            ("HTTP/1.1: concurrent requests to multiple origins", Http1MultipleOrigins),
            ("HTTP/1.1: keep-alive connection reuse", Http1KeepAliveReuse),
            ("HTTP/2: 20 concurrent streams on one shared client", () => Http2Concurrent(20, 1)),
            ("HTTP/2: 100 concurrent streams on one shared client", () => Http2Concurrent(100, 2)),
            ("HTTP/2: 20 concurrent streams, 3 rounds", () => Http2Concurrent(20, 3)),
            ("HTTP/2: multiplexed streams are not serialized", Http2NotSerialized),
            ("Lifecycle: cancel a HTTP/1.1 request while a read is pending", Http1CancelWhileReading),
            ("Lifecycle: cancel a HTTP/2 request while a read is pending", Http2CancelWhileReading),
            ("Lifecycle: cancel a HTTP/1.1 request while a write is pending", Http1CancelWhileWriting),
            ("Lifecycle: cancel a HTTP/2 request while a write is pending", Http2CancelWhileWriting),
            ("Lifecycle: dispose the client while HTTP/1.1 requests are active", DisposeWhileHttp1RequestsAreActive),
            ("Lifecycle: dispose the client while HTTP/2 requests are active", DisposeWhileHttp2RequestsAreActive),
            ("Lifecycle: a failed HTTP/1.1 connection is not reused", Http1FailedConnectionIsNotReused),
            ("Lifecycle: a failed HTTP/2 connection is not reused", Http2FailedConnectionIsNotReused),
            ("Lifecycle: chunked and content-length framing is preserved", Http1Framing),
            ("HTTP/2: concurrent POST requests with bodies", Http2ConcurrentPost),
            ("HTTP/2: 50 concurrent responses of 256 KB", Http2LargeResponses),
            ("Network: 20 concurrent HTTPS requests to a real HTTP/2 server", RealWorldHttp2)
        ];

        /// <summary>
        /// The original repro: one shared client, many concurrent requests over TLS with ALPN selecting h2.
        /// Opt-in, because it needs internet access.
        /// </summary>
        private static async Task RealWorldHttp2()
        {
            if (Environment.GetEnvironmentVariable("MVNET_TEST_NETWORK") != "1")
            {
                throw new TestSkippedException("set MVNET_TEST_NETWORK=1 to run the internet test");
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
                    Assert.Equal(200, status, "status code");
                    Assert.True(length > 0, "empty response body");
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failures);
                    Console.WriteLine($"      #{i}: {ex.GetType().Name}: {ex.Message}");
                    throw;
                }
            });

            await Task.WhenAll(tasks);
            stopwatch.Stop();

            Console.WriteLine($"      {concurrency} requests in {stopwatch.ElapsedMilliseconds} ms, {failures} failed");
        }

        #region HTTP/1.1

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
                    Assert.Equal(200, status, "status code");
                    Assert.Equal(expected, length, "body length");
                });

                await Task.WhenAll(tasks);
            }

            Assert.Equal(concurrency * rounds, server.CompletedRequests, "requests that reached the server");
            Assert.True(server.MaxConcurrentExchanges > 1,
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

            Assert.Equal(10, first.CompletedRequests, "requests of the first origin");
            Assert.Equal(10, second.CompletedRequests, "requests of the second origin");
            Assert.True(first.MaxConcurrentExchanges > 1, "the first origin was serialized");
            Assert.True(second.MaxConcurrentExchanges > 1, "the second origin was serialized");

            async Task CheckAsync(string url)
            {
                var (status, _) = await client.GetAsync(url, HttpVersion.Version11);
                Assert.Equal(200, status, "status code");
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

                Assert.Equal(200, status, "status code");
                Assert.Equal(9, length, "body length");
            }

            Assert.Equal(5, server.CompletedRequests, "requests that reached the server");
            Assert.Equal(1, server.AcceptedConnections, "the keep-alive connection was not reused");
        }

        private static async Task Http1Framing()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();

            var (status, length) = await client.GetAsync(server.Url("/bytes/1024"), HttpVersion.Version11,
                connection: "keep-alive");
            Assert.Equal(200, status, "content-length status");
            Assert.Equal(1024, length, "content-length body");

            var (chunkedStatus, chunkedLength) = await client.GetAsync(server.Url("/bytes/777"), HttpVersion.Version11,
                connection: "keep-alive");
            Assert.Equal(200, chunkedStatus, "second response status");
            Assert.Equal(777, chunkedLength, "second response body");
            Assert.Equal(1, server.AcceptedConnections, "the reused connection produced a wrong response");
        }

        #endregion

        #region HTTP/2

        private static async Task Http2Concurrent(int concurrency, int rounds)
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(30) };
            using var client = new FetchClient();

            for (int round = 0; round < rounds; round++)
            {
                var tasks = Enumerable.Range(0, concurrency).Select(async _ =>
                {
                    var (status, length) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
                    Assert.Equal(200, status, "status code");
                    Assert.Equal(server.BodySize, length, "body length");
                });

                await Task.WhenAll(tasks);
            }

            Assert.Equal(concurrency * rounds, server.CompletedRequests, "streams that reached the server");
            Assert.True(server.MaxConcurrentStreams >= Math.Min(concurrency, 10),
                $"the streams were not multiplexed (max {server.MaxConcurrentStreams} at the same time)");
            Assert.Equal(1, server.AcceptedConnections, "the requests did not share a single HTTP/2 connection");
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
                Assert.Equal(200, status, "status code");
                Assert.Equal(256 * 1024, length, "body length");
            });

            await Task.WhenAll(tasks);
            Assert.Equal(1, server.AcceptedConnections, "connections");
            Assert.True(server.MaxConcurrentStreams >= 10, $"the streams were not multiplexed (max {server.MaxConcurrentStreams})");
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
            Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(800),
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
                Assert.Equal(200, status, "status code");
                Assert.Equal(server.BodySize, length, "body length");
            });

            await Task.WhenAll(tasks);

            Assert.Equal(20, server.CompletedRequests, "streams that reached the server");
            Assert.Equal(1, server.AcceptedConnections, "the POST requests did not share a single connection");
        }

        #endregion

        #region Lifecycle

        private static async Task Http1CancelWhileReading()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/slow/5000"), HttpVersion.Version11, cancellation.Token));

            var (status, _) = await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            Assert.Equal(200, status, "the client is unusable after a cancelled read");
        }

        private static async Task Http2CancelWhileReading()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(1000) };
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20, cancellation.Token));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            Assert.Equal(200, status, "the connection is unusable after a cancelled stream");
        }

        private static async Task Http1CancelWhileWriting()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            using var content = new ByteArrayContent(new byte[8 * 1024 * 1024]);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/stall"), HttpVersion.Version11, cancellation.Token, content: content));

            var (status, _) = await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            Assert.Equal(200, status, "the client is unusable after a cancelled write");
        }

        private static async Task Http2CancelWhileWriting()
        {
            // The window is never widened: the client can send 65535 bytes and then has to wait, so the write is
            // still pending when the token is cancelled.
            await using var server = new Http2TestServer { FlowControlUpdates = false };
            using var client = new FetchClient();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            using var content = new ByteArrayContent(new byte[4 * 1024 * 1024]);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20, cancellation.Token, content: content));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            Assert.Equal(200, status, "the connection is unusable after a cancelled write");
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

            await Assert.CompletesWithoutHanging(tasks, TimeSpan.FromSeconds(5),
                "the requests never completed after the client was disposed");

            using var other = new FetchClient();
            var (status, _) = await other.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            Assert.Equal(200, status, "a new client cannot work after the previous one was disposed");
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

            await Assert.CompletesWithoutHanging(tasks, TimeSpan.FromSeconds(5),
                "the requests never completed after the client was disposed");

            using var other = new FetchClient();
            var (status, _) = await other.GetAsync(server.Url("/"), HttpVersion.Version20);
            Assert.Equal(200, status, "a new client cannot work after the previous one was disposed");
        }

        private static async Task Http1FailedConnectionIsNotReused()
        {
            await using var server = new Http1TestServer();
            using var client = new FetchClient();

            server.FailNextConnection = true;

            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11));

            var (status, length) = await client.GetAsync(server.Url("/bytes/3"), HttpVersion.Version11);
            Assert.Equal(200, status, "the client is unusable after a failed connection");
            Assert.Equal(3, length, "body length");
        }

        private static async Task Http2FailedConnectionIsNotReused()
        {
            await using var server = new Http2TestServer();
            using var client = new FetchClient();

            server.FailNextConnection = true;

            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            Assert.Equal(200, status, "the client is unusable after a failed connection");
        }

        #endregion
    }
}
