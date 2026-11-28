namespace MVNet.Protocols.Http2
{
    /// <summary>
    /// The state of one HTTP/2 stream. All mutable members are guarded by the lock of the owning
    /// <see cref="Http2Connection"/>; the completion source is what a waiting request awaits.
    /// </summary>
    internal sealed class Http2Stream
    {
        public Http2Stream(int id, bool readBody)
        {
            Id = id;
            ReadBody = readBody;
        }

        public int Id { get; }

        /// <summary>
        /// Whether the response body is collected. When false the stream is reset as soon as the headers arrived.
        /// </summary>
        public bool ReadBody { get; }

        /// <summary>
        /// The remaining bytes this stream may send (the peer's window for the stream).
        /// </summary>
        public long SendWindow { get; set; }

        /// <summary>
        /// How many bytes of the request body were already turned into DATA frames.
        /// </summary>
        public int DataOffset { get; set; }

        /// <summary>
        /// Whether END_STREAM was already sent for the request body.
        /// </summary>
        public bool RequestEnded { get; set; }

        /// <summary>
        /// Whether the final response headers arrived.
        /// </summary>
        public bool FinalHeadersReceived { get; set; }

        /// <summary>
        /// Whether the stream is finished (completed, failed or reset).
        /// </summary>
        public bool Completed { get; set; }

        public int Status { get; set; }

        public List<KeyValuePair<string, string>> Headers { get; set; } = new();

        public MemoryStream? Body { get; set; }

        /// <summary>
        /// Bytes received on this stream that were not given back to the server with a WINDOW_UPDATE yet.
        /// </summary>
        public long ReceiveUnacked { get; set; }

        public TaskCompletionSource<Http2Response> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
