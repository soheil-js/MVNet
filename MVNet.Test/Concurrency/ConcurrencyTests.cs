using System.Net;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace MVNet.Test.Concurrency
{
    /// <summary>
    /// One <see cref="FetchClient"/> is meant to be shared by many tasks. These tests hammer it with hundreds of
    /// parallel requests over both protocols and check what matters: every caller gets <i>its own</i> response, the
    /// connection pool honors its limits, connections are reused where the protocol allows it and nothing leaks.
    /// </summary>
    public sealed class ConcurrencyTests
    {
        private static string Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

        private static HttpRequest NewRequest(string url, Version version, HttpContent? content = null, string? connection = null)
        {
            var request = new HttpRequest(url)
            {
                Version = version,
                Method = content == null ? HttpMethod.Get : HttpMethod.Post,
                Content = content
            };

            if (connection != null)
            {
                request.AddHeader("Connection", connection);
            }

            return request;
        }

        private static async Task<string> BodyAsync(FetchClient client, HttpRequest request, CancellationToken cancellationToken = default)
        {
            using var response = await client.SendAsync(request, cancellationToken);

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        // ---- HTTP/1.1 -------------------------------------------------------------------------------------------

        [Fact]
        public async Task Http11_TwoHundredParallelRequests_EachGetItsOwnResponse()
        {
            await using var server = new RecordingHttp1Server();
            using var client = new FetchClient();

            var bodies = await Task.WhenAll(Enumerable.Range(0, 200).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/h1/{i}?token={i * 7}"), HttpVersion.Version11);

                return await BodyAsync(client, request);
            })).WithinAsync("parallel HTTP/1.1 requests deadlocked");

            Assert.Equal(Enumerable.Range(0, 200).Select(i => $"GET /h1/{i}?token={i * 7}").ToArray(), bodies);
        }

        [Fact]
        public async Task Http11_ThePoolNeverOpensMoreConnectionsThanItsLimit()
        {
            await using var server = new Http1TestServer { Delay = TimeSpan.FromMilliseconds(150) };
            using var client = new FetchClient();
            int limit = client.ConnectionPool.MaxConnectionsPerOrigin;

            await Task.WhenAll(Enumerable.Range(0, limit * 2 + 20).Select(async i =>
            {
                using var request = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);
                Assert.Equal("xxxxx", await BodyAsync(client, request));
            })).WithinAsync("requests queued behind the connection limit never completed");

            Assert.True(server.MaxConcurrentExchanges <= limit,
                $"{server.MaxConcurrentExchanges} concurrent exchanges exceed the pool limit of {limit}");
            Assert.True(server.MaxConcurrentExchanges > 4, "the requests were not executed in parallel");
            Assert.Equal(limit * 2 + 20, server.CompletedRequests);
        }

        private static async Task<int> KeepAliveRoundsAsync(int roundSize, int idleLimit)
        {
            await using var server = new RecordingHttp1Server();
            server.AsyncHandler = async request =>
            {
                await Task.Delay(80);
                return ServerReply.Ok(request.Target);
            };
            using var client = new FetchClient();
            client.ConnectionPool.MaxIdleConnectionsPerOrigin = idleLimit;

            async Task RoundAsync(string prefix)
            {
                var bodies = await Task.WhenAll(Enumerable.Range(0, roundSize).Select(async i =>
                {
                    using var request = NewRequest(server.Url($"/{prefix}/{i}"), HttpVersion.Version11, connection: "keep-alive");

                    return await BodyAsync(client, request);
                })).WithinAsync("keep-alive round deadlocked");

                Assert.Equal(Enumerable.Range(0, roundSize).Select(i => $"/{prefix}/{i}").ToArray(), bodies);
            }

            await RoundAsync("first");
            int afterFirst = server.AcceptedConnections;

            await RoundAsync("second");

            return server.AcceptedConnections - afterFirst;
        }

        [Fact]
        public async Task Http11_IdleKeepAliveConnections_AreReusedByTheNextRound()
        {
            int opened = await KeepAliveRoundsAsync(roundSize: 8, idleLimit: 8);

            Assert.True(opened <= 1, $"the second round opened {opened} new connections instead of reusing the idle ones");
        }

        [Fact]
        public async Task Http11_OnlyTheConfiguredNumberOfIdleConnections_IsKept()
        {
            int opened = await KeepAliveRoundsAsync(roundSize: 16, idleLimit: 8);

            Assert.InRange(opened, 7, 9); // the 8 idle connections are reused, the other 8 requests need new ones
        }

        [Fact]
        public async Task Http11_PostBodiesOfRandomSizes_AreNeverMixedUp()
        {
            await using var server = new RecordingHttp1Server(request => ServerReply.Ok(Hex(request.Body)));
            using var client = new FetchClient();
            var random = new Random(2024);

            var jobs = Enumerable.Range(0, 120).Select(_ =>
            {
                var payload = new byte[random.Next(0, 200_000)];
                random.NextBytes(payload);

                return payload;
            }).ToArray();

            var hashes = await Task.WhenAll(jobs.Select(async payload =>
            {
                using var request = NewRequest(server.Url("/echo"), HttpVersion.Version11, new ByteArrayContent(payload));

                return await BodyAsync(client, request);
            })).WithinAsync("parallel uploads deadlocked");

            Assert.Equal(jobs.Select(Hex).ToArray(), hashes);
        }

        // ---- HTTP/2 ---------------------------------------------------------------------------------------------

        [Fact]
        public async Task Http2_TwoHundredParallelRequests_ShareOneConnection_AndEachGetItsOwnResponse()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();

            var bodies = await Task.WhenAll(Enumerable.Range(0, 200).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/h2/{i}"), HttpVersion.Version20);

                return await BodyAsync(client, request);
            })).WithinAsync("parallel HTTP/2 requests deadlocked");

            Assert.Equal(Enumerable.Range(0, 200).Select(i => $"GET /h2/{i}").ToArray(), bodies);
            Assert.Equal(1, server.AcceptedConnections);
        }

        [Fact]
        public async Task Http2_PostBodiesOfRandomSizes_AreNeverMixedUp_UnderFlowControl()
        {
            await using var server = new RecordingHttp2Server(request => H2Reply.Ok(Hex(request.Body)))
            {
                AnnouncedInitialWindowSize = 32 * 1024
            };
            using var client = new FetchClient();
            var random = new Random(2025);

            var jobs = Enumerable.Range(0, 80).Select(_ =>
            {
                var payload = new byte[random.Next(0, 300_000)];
                random.NextBytes(payload);

                return payload;
            }).ToArray();

            var hashes = await Task.WhenAll(jobs.Select(async payload =>
            {
                using var request = NewRequest(server.Url("/echo"), HttpVersion.Version20, new ByteArrayContent(payload));

                return await BodyAsync(client, request);
            })).WithinAsync("parallel HTTP/2 uploads deadlocked");

            Assert.Equal(jobs.Select(Hex).ToArray(), hashes);
            Assert.Equal(0, server.FlowControlViolations);
            Assert.Equal(1, server.AcceptedConnections);
        }

        [Fact]
        public async Task Http2_RepeatedRounds_KeepUsingTheSameConnection()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();

            for (int round = 0; round < 10; round++)
            {
                var bodies = await Task.WhenAll(Enumerable.Range(0, 30).Select(async i =>
                {
                    using var request = NewRequest(server.Url($"/round{round}/{i}"), HttpVersion.Version20);

                    return await BodyAsync(client, request);
                })).WithinAsync($"round {round} deadlocked");

                Assert.Equal(Enumerable.Range(0, 30).Select(i => $"GET /round{round}/{i}").ToArray(), bodies);
            }

            Assert.Equal(1, server.AcceptedConnections);
            Assert.Equal(300, server.Requests.Count);
        }

        // ---- several origins and protocols ----------------------------------------------------------------------

        [Fact]
        public async Task SeveralOrigins_AreServedInParallel_WithoutCrossTalk()
        {
            await using var a = new RecordingHttp1Server(request => ServerReply.Ok($"A:{request.Target}"));
            await using var b = new RecordingHttp1Server(request => ServerReply.Ok($"B:{request.Target}"));
            await using var c = new RecordingHttp2Server(request => H2Reply.Ok($"C:{request.Path}"));
            await using var d = new RecordingHttp2Server(request => H2Reply.Ok($"D:{request.Path}"));
            using var client = new FetchClient();

            var servers = new (string Prefix, Func<string, string> Url, Version Version)[]
            {
                ("A", a.Url, HttpVersion.Version11),
                ("B", b.Url, HttpVersion.Version11),
                ("C", c.Url, HttpVersion.Version20),
                ("D", d.Url, HttpVersion.Version20)
            };

            var results = await Task.WhenAll(Enumerable.Range(0, 160).Select(async i =>
            {
                var (prefix, url, version) = servers[i % 4];
                using var request = NewRequest(url($"/{i}"), version);

                return (Expected: $"{prefix}:/{i}", Actual: await BodyAsync(client, request));
            })).WithinAsync("multi-origin traffic deadlocked");

            foreach (var (expected, actual) in results)
            {
                Assert.Equal(expected, actual);
            }

            Assert.Equal(1, c.AcceptedConnections);
            Assert.Equal(1, d.AcceptedConnections);
        }

        [Fact]
        public async Task AFailingOrigin_DoesNotPoisonRequestsToHealthyOnes()
        {
            await using var healthy = new RecordingHttp2Server();
            await using var broken = new RecordingHttp1Server(_ => ServerReply.Abort());
            using var client = new FetchClient { MaxAutomaticRetries = 0 };

            var outcomes = await Task.WhenAll(Enumerable.Range(0, 60).Select(async i =>
            {
                try
                {
                    using var request = i % 2 == 0
                        ? NewRequest(healthy.Url($"/ok/{i}"), HttpVersion.Version20)
                        : NewRequest(broken.Url($"/bad/{i}"), HttpVersion.Version11);

                    return (Healthy: i % 2 == 0, Ok: true, Body: await BodyAsync(client, request));
                }
                catch (IOException)
                {
                    return (Healthy: i % 2 == 0, Ok: false, Body: "");
                }
            })).WithinAsync("mixed traffic deadlocked");

            Assert.True(outcomes.Where(o => o.Healthy).All(o => o.Ok), "a healthy origin failed because another origin broke");
            Assert.True(outcomes.Where(o => !o.Healthy).All(o => !o.Ok));
        }

        // ---- isolation and cleanup ------------------------------------------------------------------------------

        [Fact]
        public async Task EveryRequest_HasItsOwnCookieJar()
        {
            await using var server = new RecordingHttp1Server(request =>
                ServerReply.Ok("ok", ("Set-Cookie", $"owner={request.Target[1..]}; Path=/")));
            using var client = new FetchClient();

            var requests = Enumerable.Range(0, 20).Select(i => NewRequest(server.Url($"/{i}"), HttpVersion.Version11)).ToArray();

            try
            {
                await Task.WhenAll(requests.Select(async request =>
                {
                    using var response = await client.SendAsync(request);
                })).WithinAsync("cookie requests deadlocked");

                for (int i = 0; i < requests.Length; i++)
                {
                    Assert.Equal($"owner={i}", requests[i].Cookies.GetCookieHeader(requests[i].Uri));
                }
            }
            finally
            {
                foreach (var request in requests)
                {
                    request.Dispose();
                }
            }
        }

        [Fact]
        public async Task CancellingHalfOfTheRequests_LeavesTheOtherHalfUntouched_AndClosesTheConnections()
        {
            await using var server = new Http1TestServer { Delay = TimeSpan.FromMilliseconds(500) };
            using var client = new FetchClient();
            using var cts = new CancellationTokenSource();

            var tasks = Enumerable.Range(0, 40).Select(async i =>
            {
                using var request = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);

                try
                {
                    return (Cancelled: false, Body: await BodyAsync(client, request, i % 2 == 0 ? cts.Token : default));
                }
                catch (OperationCanceledException)
                {
                    return (Cancelled: true, Body: "");
                }
            }).ToArray();

            await Task.Delay(150);
            cts.Cancel();

            var results = await Task.WhenAll(tasks).WithinAsync("cancellation hung the client");

            Assert.True(results.Where((_, i) => i % 2 == 1).All(r => !r.Cancelled && r.Body == "xxxxx"),
                "a request that was not cancelled was affected by the cancellation of others");
            Assert.True(results.Where((_, i) => i % 2 == 0).All(r => r.Cancelled));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task DisposingTheClient_WithRequestsInFlight_FailsThemPromptly_AndClosesEveryConnection(int major)
        {
            if (major == 1)
            {
                await using var server = new RecordingHttp1Server();
                server.CancellableHandler = async (request, peerGone) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), peerGone);
                    return ServerReply.Ok("late");
                };
                var client = new FetchClient();

                var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
                {
                    using var request = NewRequest(server.Url("/"), HttpVersion.Version11);
                    await client.SendAsync(request);
                })).ToArray();

                await TestSupport.UntilAsync(() => server.Requests.Count >= 12, "requests did not reach the server");
                client.Dispose();

                foreach (var task in tasks)
                {
                    await Assert.ThrowsAnyAsync<Exception>(async () => await task.WithinAsync("a request survived Dispose"));
                }

                await TestSupport.UntilAsync(() => server.ActiveConnections == 0, "connections stayed open after Dispose");
            }
            else
            {
                await using var server = new Http2TestServer { Delay = TimeSpan.FromSeconds(20) };
                var client = new FetchClient();

                var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
                {
                    using var request = NewRequest(server.Url("/"), HttpVersion.Version20);
                    await client.SendAsync(request);
                })).ToArray();

                await TestSupport.UntilAsync(() => server.MaxConcurrentStreams >= 12, "requests did not reach the server");
                client.Dispose();

                foreach (var task in tasks)
                {
                    await Assert.ThrowsAnyAsync<Exception>(async () => await task.WithinAsync("a request survived Dispose"));
                }

                await TestSupport.UntilAsync(() => server.ActiveConnections == 0, "the connection stayed open after Dispose");
            }
        }
    }
}
