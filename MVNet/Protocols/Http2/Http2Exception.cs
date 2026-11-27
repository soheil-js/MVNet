namespace MVNet.Protocols.Http2
{
    /// <summary>
    /// An HTTP/2 protocol error, either detected locally or reported by the server (RST_STREAM / GOAWAY).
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

        public Http2Exception(Http2ErrorCode errorCode, string message, bool isConnectionError = true)
            : base($"HTTP/2 {(isConnectionError ? "connection" : "stream")} error ({errorCode}): {message}")
        {
            ErrorCode = errorCode;
            IsConnectionError = isConnectionError;
        }

        public Http2Exception(Http2ErrorCode errorCode, string message, Exception innerException, bool isConnectionError = true)
            : base($"HTTP/2 {(isConnectionError ? "connection" : "stream")} error ({errorCode}): {message}", innerException)
        {
            ErrorCode = errorCode;
            IsConnectionError = isConnectionError;
        }
    }
}
