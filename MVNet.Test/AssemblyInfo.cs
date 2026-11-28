using Xunit;

// The suite drives real sockets and several tests measure how many exchanges/streams are in flight at the same
// time (Http1TestServer.MaxConcurrentExchanges, Http2TestServer.MaxConcurrentStreams). Those measurements, and the
// stall/cancellation tests, assume that no other test is competing for threads, sockets or the thread pool, which
// is exactly how the previous console runner executed them: one after the other.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
