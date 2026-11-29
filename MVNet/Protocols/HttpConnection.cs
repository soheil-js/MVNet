using System.Net.Security;
using System.Net.Sockets;
using MVNet.Transport;

namespace MVNet.Protocols
{
    /// <summary>
    /// An established connection to the origin server (after the proxy tunnel and the TLS handshake).
    /// It is handed to the <see cref="IHttpProtocolHandler"/> that was selected for the request.
    /// <para>
    /// The connection owns the socket and the <see cref="TransportConnection"/> that serializes all I/O on it.
    /// Protocol handlers must perform their reads and writes through <see cref="Transport"/>, which is the only
    /// place that guarantees that two operations are never pending on the same stream at the same time.
    /// </para>
    /// </summary>
    public sealed class HttpConnection : IDisposable
    {
        private readonly TcpClient tcpClient;
        private readonly NetworkStream networkStream;
        private readonly CoordinatedStream streamView;
        private bool reusable;
        private int disposed;

        /// <summary>
        /// The URI the connection was opened for.
        /// </summary>
        public Uri Uri { get; }

        /// <summary>
        /// The coordinated transport of this connection. All protocol I/O goes through it.
        /// </summary>
        public TransportConnection Transport { get; }

        /// <summary>
        /// A <see cref="Stream"/> view over <see cref="Transport"/>. Every operation of this stream is
        /// serialized with the operations performed through leases, so it cannot violate the I/O rules of the
        /// underlying stream either.
        /// </summary>
        public Stream Stream => streamView;

        /// <summary>
        /// Whether the connection is protected by TLS.
        /// </summary>
        public bool IsTls { get; }

        /// <summary>
        /// The protocol selected through ALPN, or <c>default</c> if ALPN was not used or the server did not select one.
        /// </summary>
        public SslApplicationProtocol NegotiatedProtocol { get; }

        /// <summary>
        /// Whether the connection is closed.
        /// </summary>
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        /// <summary>
        /// The protocol handler this connection was created for.
        /// </summary>
        internal IHttpProtocolHandler? Handler { get; set; }

        /// <summary>
        /// Set by the protocol handler at the end of an exchange when the connection may be used for another
        /// request. HTTP/1.1 sets it after a complete, exactly framed response; HTTP/2 connections are
        /// multiplexed instead and never rely on this flag.
        /// <para>
        /// A connection whose transport faulted (an I/O operation timed out in the middle of a message) is never
        /// reusable, whatever the handler recorded: the stream is no longer aligned with a message boundary, so the
        /// pool has to close it instead of handing it to the next request.
        /// </para>
        /// </summary>
        internal bool IsReusable
        {
            get => reusable && !Transport.IsFaulted;
            set => reusable = value;
        }

        /// <summary>
        /// The multiplexed protocol state of this connection, when the negotiated protocol supports it.
        /// </summary>
        internal Http2.Http2Connection? MultiplexedConnection { get; set; }

        internal HttpConnection(Uri uri, TcpClient tcpClient, NetworkStream networkStream, Stream stream,
            bool isTls, SslApplicationProtocol negotiatedProtocol)
        {
            Uri = uri;
            this.tcpClient = tcpClient;
            this.networkStream = networkStream;
            IsTls = isTls;
            NegotiatedProtocol = negotiatedProtocol;

            Transport = new TransportConnection(stream);
            streamView = new CoordinatedStream(Transport);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            // Closing the multiplexed state first fails its pending streams with a clear exception.
            MultiplexedConnection?.Dispose();

            // Then close the transport, which cancels pending waits and disposes the TLS stream.
            Transport.Dispose();

            try
            {
                networkStream.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }

            try
            {
                tcpClient.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
