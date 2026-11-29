namespace MVNet.Protocols.Http2
{
    /// <summary>
    /// An HTTP/2 protocol error, either detected locally or reported by the server (RST_STREAM / GOAWAY).
    /// <para>
    /// Errors are classified into the two scopes of RFC 9113, section 5.4.2: a <em>stream</em> error affects exactly
    /// one stream and the connection keeps serving every other stream, while a <em>connection</em> error makes every
    /// stream fail and closes the connection.
    /// </para>
    /// </summary>
    public sealed class Http2Exception : Exception
    {
        /// <summary>
        /// The HTTP/2 error code.
        /// </summary>
        public Http2ErrorCode ErrorCode { get; }

        /// <summary>
        /// True if the whole connection is affected, false if only the request's stream.
        /// </summary>
        public bool IsConnectionError { get; }

        /// <summary>
        /// The stream the error belongs to, or 0 for a connection-level error.
        /// </summary>
        public int StreamId { get; }

        /// <summary>
        /// True when the peer provably never processed the request, so sending it again on another connection cannot
        /// execute it twice (for example a stream above the last stream id of a GOAWAY, or a REFUSED_STREAM reset).
        /// <para>
        /// This is only information: no retry policy is applied by the client.
        /// </para>
        /// </summary>
        public bool IsRetryable { get; }

        public Http2Exception(Http2ErrorCode errorCode, string message, bool isConnectionError = true,
            int streamId = 0, bool isRetryable = false)
            : base($"HTTP/2 {(isConnectionError ? "connection" : "stream")} error ({errorCode}): {message}")
        {
            ErrorCode = errorCode;
            IsConnectionError = isConnectionError;
            StreamId = streamId;
            IsRetryable = isRetryable;
        }

        public Http2Exception(Http2ErrorCode errorCode, string message, Exception innerException,
            bool isConnectionError = true, int streamId = 0, bool isRetryable = false)
            : base($"HTTP/2 {(isConnectionError ? "connection" : "stream")} error ({errorCode}): {message}",
                innerException)
        {
            ErrorCode = errorCode;
            IsConnectionError = isConnectionError;
            StreamId = streamId;
            IsRetryable = isRetryable;
        }
    }
}
