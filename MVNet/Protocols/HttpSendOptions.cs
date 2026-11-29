namespace MVNet.Protocols
{
    /// <summary>
    /// Per-send settings that <see cref="FetchClient"/> passes to the protocol handler.
    /// </summary>
    public sealed class HttpSendOptions
    {
        /// <summary>
        /// Whether to read the body of the response (see <see cref="FetchClient.ReadResponseContent"/>).
        /// </summary>
        public bool ReadResponseContent { get; init; } = true;

        /// <summary>
        /// The inactivity timeout of the exchange: the maximum time a single read or write may wait for the peer to
        /// make progress (see <see cref="FetchClient.ReadWriteTimeOut"/>).
        /// <para>
        /// It is <b>not</b> a deadline for the whole response. Every successful read (or write) ends its own wait and
        /// starts a new one, so a server that keeps sending a body slowly is allowed to take as long as it needs;
        /// only a server that stops sending (or stops reading a request body) is timed out. HTTP/2 measures the same
        /// property on the connection's byte stream, which is what makes it apply to a multiplexed connection without
        /// turning into a total deadline for each stream.
        /// </para>
        /// <para>
        /// <see cref="Timeout.InfiniteTimeSpan"/> (and <see cref="TimeSpan.Zero"/> or a negative value) disables the
        /// timeout, leaving only the caller's <see cref="CancellationToken"/> to end the wait.
        /// </para>
        /// </summary>
        public TimeSpan ReadWriteTimeout { get; init; } = Timeout.InfiniteTimeSpan;

        /// <summary>
        /// If not null, handlers add the raw bytes they sent to the network (see <see cref="FetchClient.RawRequests"/>).
        /// </summary>
        public ICollection<byte[]>? RawRequests { get; init; }
    }
}
