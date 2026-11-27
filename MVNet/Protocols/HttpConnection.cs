using System.Net.Security;
using System.Net.Sockets;

namespace MVNet.Protocols
{
    /// <summary>
    /// An established connection to the origin server (after the proxy tunnel and the TLS handshake).
    /// It is handed to the <see cref="IHttpProtocolHandler"/> that was selected for the request.
    /// </summary>
    public sealed class HttpConnection : IDisposable
    {
        private readonly TcpClient tcpClient;
        private readonly NetworkStream networkStream;

        /// <summary>
        /// The URI the connection was opened for.
        /// </summary>
        public Uri Uri { get; }

        /// <summary>
        /// The stream to read from and write to (the <see cref="SslStream"/> when <see cref="IsTls"/> is true).
        /// </summary>
        public Stream Stream { get; }

        /// <summary>
        /// Whether the connection is protected by TLS.
        /// </summary>
        public bool IsTls { get; }

        /// <summary>
        /// The protocol selected through ALPN, or <c>default</c> if ALPN was not used or the server did not select one.
        /// </summary>
        public SslApplicationProtocol NegotiatedProtocol { get; }

        internal HttpConnection(Uri uri, TcpClient tcpClient, NetworkStream networkStream, Stream stream,
            bool isTls, SslApplicationProtocol negotiatedProtocol)
        {
            Uri = uri;
            this.tcpClient = tcpClient;
            this.networkStream = networkStream;
            Stream = stream;
            IsTls = isTls;
            NegotiatedProtocol = negotiatedProtocol;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            tcpClient.Close();
            Stream.Dispose();
            networkStream.Dispose();
        }
    }
}
