using System.Net;
using MVNet.Protocols.Http2;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// HTTP/2 tests driven by the fault knobs of <see cref="Http2TestServer"/>: partial frame writes, RST_STREAM,
    /// GOAWAY while streams are active and invalid frames.
    /// </summary>
    public sealed class Http2FaultTests
    {
        [Fact]
        public async Task PartialFrameWrites_AreReassembledIntoFrames()
        {
            await using var server = new Http2TestServer
            {
                BodySize = 64,
                WriteChunkSize = 3,
                WriteChunkDelay = TimeSpan.FromMilliseconds(1)
            };

            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version20);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(64, body.Length, "body length");
            TestAssert.Equal(1, server.AcceptedConnections, "connections");
        }

        [Fact]
        public async Task RstStream_FailsOnlyThatStreamAndKeepsTheConnection()
        {
            await using var server = new Http2TestServer();
            using var client = new FetchClient();

            server.ResetNextStream = true;

            await TestAssert.ThrowsAnyAsync<Http2Exception>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

            TestAssert.Equal(200, status, "the connection has to stay usable after a RST_STREAM");
            TestAssert.Equal(1, server.AcceptedConnections, "the connection was not reused");
        }

        [Fact]
        public async Task GoAwayDuringActiveStreams_CompletesEveryRequest()
        {
            await using var server = new Http2TestServer
            {
                Delay = TimeSpan.FromMilliseconds(150),
                GoAwayAfterResponses = 1,
                GoAwayLastStreamId = 0
            };

            using var client = new FetchClient();

            int succeeded = 0;
            int failed = 0;

            var tasks = Enumerable.Range(0, 10).Select(async _ =>
            {
                try
                {
                    var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

                    if (status == 200)
                    {
                        Interlocked.Increment(ref succeeded);
                    }
                    else
                    {
                        Interlocked.Increment(ref failed);
                    }
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref failed);
                }
            }).ToArray();

            // The point of the test is that no request is left waiting: every one either got its response or was
            // failed by the GOAWAY.
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));

            TestAssert.Equal(10, succeeded + failed, "every request has to complete after GOAWAY");
            TestAssert.True(succeeded >= 1, "the response that triggered the GOAWAY has to be delivered");
        }

        [Theory]
        [InlineData(Http2ServerFault.DataBeforeHeaders)]
        [InlineData(Http2ServerFault.ContinuationWithoutHeaders)]
        [InlineData(Http2ServerFault.PingWithBadLength)]
        [InlineData(Http2ServerFault.OversizedDataFrame)]
        public async Task InvalidFrame_FailsTheRequestAndTheClientRecovers(Http2ServerFault fault)
        {
            await using var server = new Http2TestServer { Fault = fault };

            using (var client = new FetchClient())
            {
                await TestAssert.ThrowsAnyAsync<Exception>(async () =>
                    await client.GetAsync(server.Url("/"), HttpVersion.Version20));
            }

            // The recovery deliberately uses a new client: this test is about the protocol error, while the state of
            // a connection pool after a broken connection is covered by Lifecycle_FailedHttp2ConnectionIsNotReused.
            using (var recovery = new FetchClient())
            {
                var (status, _) = await recovery.GetAsync(server.Url("/"), HttpVersion.Version20);

                TestAssert.Equal(200, status, "a new connection has to work after a protocol error");
            }
        }

        [Fact]
        public async Task UnknownFrameType_IsIgnored()
        {
            await using var server = new Http2TestServer { Fault = Http2ServerFault.UnknownFrameType };
            using var client = new FetchClient();

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/")), HttpVersion.Version20);

            TestAssert.Equal(200, status, "an unknown frame type has to be ignored (RFC 9113, 4.1)");
            TestAssert.Equal(server.BodySize, body.Length, "body length");
            TestAssert.Equal(1, server.AcceptedConnections, "the connection was closed because of an unknown frame");
        }

        [Fact(Skip = "Known defect (audit F3): after a GOAWAY with active streams the multiplexed entry is never " +
                     "replaced, so the next request throws InvalidOperationException. " +
                     "Unskip when a drained GOAWAY connection is removed from the pool.")]
        public async Task RequestAfterGoAway_SucceedsOnANewConnection()
        {
            await using var server = new Http2TestServer
            {
                GoAwayAfterResponses = 1,
                GoAwayLastStreamId = 0
            };

            using var client = new FetchClient();

            var (first, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, first, "first request");

            var (second, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, second, "the request after GOAWAY has to succeed on a new connection");
        }
    }
}
