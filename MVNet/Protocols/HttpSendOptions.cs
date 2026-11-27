namespace MVNet.Protocols
{
    /// <summary>
    /// Per-send settings that <see cref="HttpClient"/> passes to the protocol handler.
    /// </summary>
    public sealed class HttpSendOptions
    {
        /// <summary>
        /// Whether to read the body of the response (see <see cref="HttpClient.ReadResponseContent"/>).
        /// </summary>
        public bool ReadResponseContent { get; init; } = true;

        /// <summary>
        /// The maximum time to wait for data from the server, or <see cref="Timeout.InfiniteTimeSpan"/>.
        /// </summary>
        public TimeSpan ReadWriteTimeout { get; init; } = Timeout.InfiniteTimeSpan;

        /// <summary>
        /// If not null, handlers add the raw bytes they sent to the network (see <see cref="HttpClient.RawRequests"/>).
        /// </summary>
        public ICollection<byte[]>? RawRequests { get; init; }
    }
}
