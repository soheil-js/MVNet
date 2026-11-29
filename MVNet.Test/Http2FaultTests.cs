using System.Net;
using MVNet.Protocols.Http2;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// HTTP/2 tests driven by the fault knobs of <see cref="Http2TestServer"/>: partial frame writes, RST_STREAM,
    /// GOAWAY while streams are active, GOAWAY followed by a new request, late frames for closed and idle streams,
    /// stream level flow control errors and connection shutdown with concurrent streams.
    /// </summary>
    public sealed class Http2FaultTests
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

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
        public async Task RstStream_RefusedStream_IsReportedAsRetryable()
        {
            await using var server = new Http2TestServer { ResetStreamErrorCode = 7 }; // REFUSED_STREAM
            using var client = new FetchClient();

            server.ResetNextStream = true;

            Http2Exception? error = null;

            try
            {
                await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            }
            catch (Http2Exception ex)
            {
                error = ex;
            }

            TestAssert.True(error != null, "REFUSED_STREAM has to fail the request");
            TestAssert.True(!error!.IsConnectionError, "a RST_STREAM is a stream level error");
            TestAssert.True(error.IsRetryable, "REFUSED_STREAM guarantees that the request never ran");
            TestAssert.Equal(1, server.ActiveConnections, "the connection has to stay open");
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
            await Task.WhenAll(tasks).WaitAsync(TestTimeout);

            TestAssert.Equal(10, succeeded + failed, "every request has to complete after GOAWAY");
            TestAssert.True(succeeded >= 1, "the response that triggered the GOAWAY has to be delivered");
        }

        [Fact]
        public async Task GoAway_StreamsWithinLastStreamIdComplete()
        {
            await using var server = new Http2TestServer
            {
                Delay = TimeSpan.FromMilliseconds(150),
                // The GOAWAY reaches the client while all ten streams are open, before any response was written.
                GoAwayAfterHeaders = 10,
                // Every stream that is already in flight was accepted by the server, so it has to be served.
                GoAwayLastStreamId = int.MaxValue
            };

            using var client = new FetchClient();

            var results = await Task.WhenAll(Enumerable.Range(0, 10)
                .Select(_ => client.GetAsync(server.Url("/"), HttpVersion.Version20))).WaitAsync(TestTimeout);

            TestAssert.True(results.All(r => r.Status == 200),
                "every stream at or below the GOAWAY last stream id has to complete");
            TestAssert.Equal(10, server.CompletedRequests, "streams that reached the server");
            TestAssert.Equal(1, server.AcceptedConnections, "connections");

            // The connection only closes once its last accepted stream is done, and that is what releases it.
            await WaitUntilAsync(() => server.ActiveConnections == 0, TimeSpan.FromSeconds(10),
                "the drained connection was not closed after its last stream completed");
        }

        [Fact]
        public async Task GoAway_UnprocessedStreamsAreReportedAsRetryable()
        {
            await using var server = new Http2TestServer
            {
                Delay = TimeSpan.FromMilliseconds(200),
                // All ten streams are registered when the GOAWAY arrives, so every one of them is judged by the
                // announced last stream id.
                GoAwayAfterHeaders = 10,
                // The server announces that it processed no stream at all, so every request provably did not run.
                GoAwayLastStreamId = 0
            };

            using var client = new FetchClient();

            int succeeded = 0;
            var streamErrors = new List<Http2Exception>();
            var unexpected = new List<Exception>();

            var tasks = Enumerable.Range(0, 10).Select(async _ =>
            {
                try
                {
                    var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

                    if (status == 200)
                    {
                        Interlocked.Increment(ref succeeded);
                    }
                }
                catch (Http2Exception ex)
                {
                    lock (streamErrors)
                    {
                        streamErrors.Add(ex);
                    }
                }
                catch (Exception ex)
                {
                    lock (unexpected)
                    {
                        unexpected.Add(ex);
                    }
                }
            }).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TestTimeout);

            TestAssert.Equal(0, succeeded, "no stream above the GOAWAY last stream id may be answered");
            TestAssert.Equal(10, streamErrors.Count, "every unprocessed stream has to report a GOAWAY failure");
            TestAssert.Equal(0, unexpected.Count,
                $"only Http2Exception may be reported (got {unexpected.FirstOrDefault()?.GetType().Name})");
            TestAssert.True(streamErrors.All(e => !e.IsConnectionError),
                "a GOAWAY failure of one stream must not be reported as a connection error");
            TestAssert.True(streamErrors.All(e => e.IsRetryable),
                "a stream above the GOAWAY last stream id was not processed and may be retried");
            TestAssert.True(streamErrors.All(e => e.StreamId != 0), "the failing stream id has to be reported");

            // The pool has to drop the drained connection so that the next request opens a new one.
            var (retryStatus, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

            TestAssert.Equal(200, retryStatus, "the same client has to recover from the drained connection");
            TestAssert.Equal(2, server.AcceptedConnections, "the drained connection was reused");
        }

        [Fact]
        public async Task RequestAfterGoAway_SucceedsOnANewConnection()
        {
            await using var server = new Http2TestServer
            {
                GoAwayAfterResponses = 1,
                GoAwayLastStreamId = int.MaxValue
            };

            using var client = new FetchClient();

            var (first, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, first, "first request");

            // The drained connection has no stream left, so it closes itself: that is what releases its socket and
            // its read lease, and what lets the pool drop the stale entry.
            await WaitUntilAsync(() => server.ActiveConnections == 0, TimeSpan.FromSeconds(10),
                "the connection that received GOAWAY was never closed");

            var (second, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, second, "the request after GOAWAY has to succeed on a new connection");
            TestAssert.Equal(2, server.AcceptedConnections, "the stale connection was reused");
        }

        [Fact]
        public async Task DataForAClosedStream_IsIgnoredInsteadOfFailingTheConnection()
        {
            await using var server = new Http2TestServer { BodySize = 1 };
            using var client = new FetchClient();

            // More streams than the 1024 closed ids the client used to remember. Stream 1 is therefore the oldest
            // closed stream of the connection: its id has to stay recognisable for the whole lifetime, otherwise a
            // late DATA frame for it is misread as an unknown stream and kills the connection.
            for (int round = 0; round < 103; round++)
            {
                var requests = Enumerable.Range(0, 10).Select(async _ =>
                {
                    var (status, length) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
                    TestAssert.Equal(200, status, "status code");
                    TestAssert.Equal(1, length, "body length");
                });

                await Task.WhenAll(requests).WaitAsync(TestTimeout);
            }

            server.Fault = Http2ServerFault.DataOnClosedStream;

            var (triggerStatus, triggerLength) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

            TestAssert.Equal(200, triggerStatus, "DATA for a closed stream must not fail the connection");
            TestAssert.Equal(1, triggerLength, "body length");
            TestAssert.Equal(1, server.AcceptedConnections, "the connection was replaced");
        }

        [Fact]
        public async Task DataForAnIdleStream_FailsTheConnection()
        {
            await using var server = new Http2TestServer { Fault = Http2ServerFault.DataOnIdleStream };
            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<Http2Exception>(async () =>
                await client.GetAsync(server.Url("/"), HttpVersion.Version20));

            var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);
            TestAssert.Equal(200, status, "the pool has to replace a connection that broke the protocol");
        }

        [Fact]
        public async Task StreamWindowUpdateError_FailsOnlyThatStream()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(100) };
            using var client = new FetchClient();

            server.Fault = Http2ServerFault.StreamWindowUpdateZero;

            int succeeded = 0;
            var streamErrors = new List<Http2Exception>();

            var tasks = Enumerable.Range(0, 2).Select(async _ =>
            {
                try
                {
                    var (status, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

                    if (status == 200)
                    {
                        Interlocked.Increment(ref succeeded);
                    }
                }
                catch (Http2Exception ex)
                {
                    lock (streamErrors)
                    {
                        streamErrors.Add(ex);
                    }
                }
            }).ToArray();

            await Task.WhenAll(tasks).WaitAsync(TestTimeout);

            TestAssert.Equal(1, succeeded, "the unrelated stream has to complete");
            TestAssert.Equal(1, streamErrors.Count, "exactly the stream with the invalid WINDOW_UPDATE has to fail");
            TestAssert.True(!streamErrors[0].IsConnectionError,
                "an invalid stream level WINDOW_UPDATE is a stream error, not a connection error");
            TestAssert.True(streamErrors[0].StreamId != 0, "the failing stream id has to be reported");
            TestAssert.Equal(1, server.AcceptedConnections, "a stream level error must not close the connection");

            var (thirdStatus, _) = await client.GetAsync(server.Url("/"), HttpVersion.Version20);

            TestAssert.Equal(200, thirdStatus, "the connection has to stay usable after a stream level error");
            TestAssert.Equal(1, server.AcceptedConnections, "the connection was replaced after a stream level error");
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

        [Fact]
        public async Task ShutdownWithConcurrentStreams_DisposesTheConnection()
        {
            await using var server = new Http2TestServer { Delay = TimeSpan.FromMilliseconds(400) };
            var client = new FetchClient();

            var tasks = Enumerable.Range(0, 10)
                .Select(_ => client.GetAsync(server.Url("/"), HttpVersion.Version20))
                .ToArray();

            await WaitUntilAsync(() => server.ActiveConnections == 1, TimeSpan.FromSeconds(10),
                "the concurrent streams never reached the server");

            client.Dispose();

            await TestAssert.CompletesWithoutHanging(tasks, TimeSpan.FromSeconds(5),
                "the streams never completed after the client was disposed");

            // Shutdown has to release the connection itself (socket and read lease), not only stop using it.
            await WaitUntilAsync(() => server.ActiveConnections == 0, TimeSpan.FromSeconds(10),
                "the HTTP/2 connection was not disposed after the client shut down");
        }

        private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string message)
        {
            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return;
                }

                await Task.Delay(20);
            }

            TestAssert.True(condition(), message);
        }
    }
}
