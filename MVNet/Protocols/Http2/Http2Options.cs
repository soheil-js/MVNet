namespace MVNet.Protocols.Http2
{
    /// <summary>
    /// Settings of the HTTP/2 implementation. The defaults are close to what mainstream browsers advertise.
    /// </summary>
    public sealed class Http2Options
    {
        /// <summary>
        /// SETTINGS_HEADER_TABLE_SIZE advertised to the server: the size of the HPACK table used to decode
        /// response headers.
        /// </summary>
        public int HeaderTableSize { get; set; } = 65536;

        /// <summary>
        /// SETTINGS_INITIAL_WINDOW_SIZE advertised to the server: how many bytes of response body the server
        /// may send on the stream before we have to acknowledge them.
        /// </summary>
        public int InitialStreamWindowSize { get; set; } = 6_291_456;

        /// <summary>
        /// The connection-level flow control window. It can only be changed with a WINDOW_UPDATE frame,
        /// which is sent right after the connection preface when this is larger than the default of 65535.
        /// </summary>
        public int InitialConnectionWindowSize { get; set; } = 15_728_640;

        /// <summary>
        /// SETTINGS_MAX_FRAME_SIZE advertised to the server (16384 to 16777215).
        /// </summary>
        public int MaxFrameSize { get; set; } = 16_384;

        /// <summary>
        /// SETTINGS_MAX_HEADER_LIST_SIZE advertised to the server. Responses whose headers are larger
        /// than this are rejected.
        /// </summary>
        public int MaxHeaderListSize { get; set; } = 262_144;

        /// <summary>
        /// The order in which the request pseudo-headers are sent. Some servers fingerprint this order.
        /// It must contain exactly :method, :authority, :scheme and :path. The default is the Chrome order.
        /// </summary>
        public IReadOnlyList<string> PseudoHeaderOrder { get; set; } = new[] { ":method", ":authority", ":scheme", ":path" };

        internal void Validate()
        {
            if (HeaderTableSize < 0)
                throw new ArgumentOutOfRangeException(nameof(HeaderTableSize));

            if (InitialStreamWindowSize < 1)
                throw new ArgumentOutOfRangeException(nameof(InitialStreamWindowSize));

            if (InitialConnectionWindowSize < 65535)
                throw new ArgumentOutOfRangeException(nameof(InitialConnectionWindowSize), "Must be at least 65535.");

            if (MaxFrameSize < 16_384 || MaxFrameSize > 16_777_215)
                throw new ArgumentOutOfRangeException(nameof(MaxFrameSize), "Must be between 16384 and 16777215.");

            if (MaxHeaderListSize < 1)
                throw new ArgumentOutOfRangeException(nameof(MaxHeaderListSize));

            var expected = new[] { ":method", ":authority", ":scheme", ":path" };
            if (PseudoHeaderOrder == null || PseudoHeaderOrder.Count != 4 || !expected.All(PseudoHeaderOrder.Contains))
                throw new ArgumentException("Must contain exactly :method, :authority, :scheme and :path.", nameof(PseudoHeaderOrder));
        }
    }
}
