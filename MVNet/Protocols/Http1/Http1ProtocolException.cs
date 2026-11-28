using System.IO;

namespace MVNet.Protocols.Http1
{
    /// <summary>
    /// Thrown when an HTTP/1.x peer sends a message that violates the framing rules of the protocol (RFC 9112).
    /// <para>
    /// The exception means the byte stream can no longer be trusted to be aligned with message boundaries, so the
    /// connection that produced it must be closed instead of returned to the pool. It derives from
    /// <see cref="IOException"/> because every caller that already handles a broken connection handles this one too.
    /// </para>
    /// </summary>
    public sealed class Http1ProtocolException : IOException
    {
        /// <summary>
        /// Creates a new instance with the given message.
        /// </summary>
        public Http1ProtocolException(string message) : base(message)
        {
        }

        /// <summary>
        /// Creates a new instance with the given message and inner exception.
        /// </summary>
        public Http1ProtocolException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }
}
