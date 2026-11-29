namespace MVNet.Protocols.Http2
{
    /// <summary>
    /// The lifecycle of an <see cref="Http2Connection"/>.
    /// <para>
    /// The three states form a one-way path and are only changed under the lock of the connection:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="Accepting"/>: the connection is fully usable. New streams may be registered and every stream in
    /// flight makes progress.
    /// </description></item>
    /// <item><description>
    /// <see cref="Draining"/>: the server sent GOAWAY, so it will not process any new stream. No stream is created
    /// any more, but the connection keeps the streams the server accepted (ids up to the GOAWAY last stream id) and
    /// runs them to completion; the streams above that id provably never ran and are failed as retryable.
    /// </description></item>
    /// <item><description>
    /// <see cref="Closed"/>: terminal. The frame reader has stopped and released its read lease, every stream was
    /// completed or failed, and the owner of the connection (the pool) disposes it.
    /// </description></item>
    /// </list>
    /// </summary>
    internal enum Http2ConnectionState
    {
        /// <summary>New streams may be opened; streams in flight are served.</summary>
        Accepting = 0,

        /// <summary>GOAWAY was received: no new streams, the accepted streams finish.</summary>
        Draining = 1,

        /// <summary>The connection is unusable and its resources are released.</summary>
        Closed = 2
    }
}
