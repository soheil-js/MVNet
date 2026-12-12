using System.Net;
using System.Security;
using System.Net.Sockets;
using System.Web;
using MVNet.Helpers;

namespace MVNet
{
    /// <summary>
    /// Can produce proxied <see cref="TcpClient"/> instances.
    /// </summary>
    public abstract class ProxyClient
    {
        /// <summary>
        /// The proxy settings.
        /// </summary>
        public ProxySettings? Settings { get; }

        /// <summary>
        /// Instantiates a proxy client with the given <paramref name="settings"/>.
        /// </summary>
        public ProxyClient(ProxySettings settings)
        {
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        /// /// <summary>
        /// Create a proxied <see cref="TcpClient"/> to the destination host.
        /// </summary>
        /// <param name="destinationHost">The host you want to connect to</param>
        /// <param name="destinationPort">The port on which the host is listening</param>
        /// <param name="receiveTimeout">
        /// The synchronous receive timeout of the socket, or <see cref="Timeout.InfiniteTimeSpan"/>. It only affects
        /// blocking socket calls; the asynchronous handshake is bounded by <paramref name="connectTimeout"/>.
        /// </param>
        /// <param name="sendTimeout">
        /// The synchronous send timeout of the socket, or <see cref="Timeout.InfiniteTimeSpan"/>. It only affects
        /// blocking socket calls.
        /// </param>
        /// <param name="connectTimeout">
        /// The maximum time the complete establishment may take, or <see cref="Timeout.InfiniteTimeSpan"/> to disable
        /// it. It covers the TCP connect <b>and</b> the proxy handshake (CONNECT or the SOCKS negotiation), so a proxy
        /// that accepts the connection and then never answers cannot hang the caller. When it elapses the socket is
        /// closed and <see cref="TimeoutException"/> is thrown; cancelling <paramref name="cancellationToken"/> is
        /// reported as <see cref="OperationCanceledException"/> instead.
        /// </param>
        /// <param name="cancellationToken">A token to cancel the connection attempt</param>
        /// <param name="tcpClient">A <see cref="TcpClient"/> instance (if null, a new one will be created)</param>
        /// <exception cref="ArgumentException">Value of <paramref name="destinationHost"/> is <see langword="null"/> or empty.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Value of <paramref name="destinationPort"/> less than 1 or greater than 65535.</exception>
        /// <exception cref="ProxyException">Error while working with the proxy.</exception>
        /// <exception cref="TimeoutException">The connection or the proxy handshake did not complete in time.</exception>
        public async Task<TcpClient> ConnectAsync(string destinationHost, int destinationPort, TimeSpan receiveTimeout, TimeSpan sendTimeout, TimeSpan connectTimeout, TcpClient? tcpClient, CancellationToken cancellationToken = default)
        {
            var client = tcpClient ?? new TcpClient()
            {
                ReceiveTimeout = ToSocketTimeout(receiveTimeout),
                SendTimeout = ToSocketTimeout(sendTimeout)
            };


            // Disable Nagle's algorithm (as System.Net.Http does). Otherwise small writes, such as the HTTP/2
            // HEADERS frames of concurrent requests, can be held back until the peer acknowledges earlier data.
            client.NoDelay = true;

            string host = string.Empty;
            int port = 0;

            // NoProxy case, connect directly to the server without proxy
            if (this is NoProxyClient)
            {
                host = destinationHost;
                port = destinationPort;
            }
            else
            {
                if (Settings == null)
                    throw new ProxyException("Proxy settings are not configured. Please provide valid proxy settings.");

                host = Settings.Host;
                port = Settings.Port;
            }
            

            // The same period bounds the TCP connect and the proxy handshake: a proxy that accepts the connection and
            // then stops talking is a connection that was not established.
            using var timeoutSource = AsyncTimeouts.IsEnabled(connectTimeout)
                ? new CancellationTokenSource(connectTimeout)
                : null;

            using var linkedSource = timeoutSource is null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

            var token = linkedSource.Token;

            // Try to connect to the proxy (or directly to the server in the NoProxy case)
            try
            {
                await client.ConnectAsync(host, port, token).ConfigureAwait(false);

                await CreateConnectionAsync(client, destinationHost, destinationPort, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                client.Close();

                // The connect timeout elapsed: this is a timeout, not a cancellation the caller asked for.
                throw new TimeoutException(
                    $"The connection to the {(this is NoProxyClient ? "server" : "proxy-server")} was not established within {connectTimeout}.",
                    ex);
            }
            catch (Exception ex)
            {
                client.Close();

                if (ex is SocketException or SecurityException)
                {
                    throw new ProxyException($"Failed to connect to {(this is NoProxyClient ? "server" : "proxy-server")}", ex);
                }

                throw;
            }

            return client;
        }

        private static int ToSocketTimeout(TimeSpan timeout)
        {
            if (timeout == Timeout.InfiniteTimeSpan || timeout <= TimeSpan.Zero)
            {
                return Timeout.Infinite;
            }

            return (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
        }

        /// <summary>
        /// Proxy protocol specific connection.
        /// </summary>
        /// <param name="tcpClient">The <see cref="TcpClient"/> that can be used to connect to the proxy over TCP</param>
        /// <param name="destinationHost">The target host that the proxy needs to connect to</param>
        /// <param name="destinationPort">The target port that the proxy needs to connect to</param>
        /// <param name="cancellationToken">
        /// A token to cancel operations. It also carries the connect timeout, so every asynchronous read and write of
        /// the handshake is bounded by the same period as the TCP connect.
        /// </param>
        protected virtual Task CreateConnectionAsync(TcpClient tcpClient, string destinationHost, int destinationPort,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();


        public static ProxyClient Parse(Uri uri, NetworkCredential? credentials = default)
        {
            ProxySettings settings = new ProxySettings
            {
                Host = uri.Host,
                Port = uri.Port
            };
            if (credentials != null)
                settings.Credentials = credentials;

            switch (uri.Scheme)
            {
                case "http":
                    return new HttpProxyClient(settings);
                case "socks4":
                    return new Socks4ProxyClient(settings);
                case "socks4a":
                    return new Socks4aProxyClient(settings);
                case "socks5":
                    return new Socks5ProxyClient(settings);
                case "ap":
                    try
                    {
                        var data = Convert.FromHexString(uri.Host).ToStringArray();
                        if (data.Length == 3)
                        {
                            settings = new ProxySettings
                            {
                                Host = data[0],
                                Port = Convert.ToInt32(data[1])
                            };
                            if (credentials != null)
                                settings.Credentials = credentials;

                            return new AzadiProxyClient(data[2], settings);
                        }
                        else
                            throw new ProxyException("Azadi proxy parsing error");
                    }
                    catch (Exception ex)
                    {
                        throw new ProxyException("Azadi proxy parsing error", ex);
                    }
                default:
                    return new NoProxyClient();
            }
        }

        public static ProxyClient Parse(string uri, NetworkCredential? credentials = default)
        {
            Uri address = new UriBuilder(uri).Uri;
            return Parse(address, credentials);
        }

        public static ProxyClient UseHappHttp(int port = 10808) =>
            Parse($"http://127.0.0.1:{port}");

        public static ProxyClient UseHappSocks(int port = 10808) =>
            Parse($"socks5://127.0.0.1:{port}");

        public static ProxyClient UseCharlesHttp(int port = 8888) =>
            Parse($"http://127.0.0.1:{port}");

        public static ProxyClient UseCharlesSocks(int port = 8889) =>
            Parse($"socks5://127.0.0.1:{port}");

        public static ProxyClient UseReqableHttp(int port = 9000) =>
            Parse($"http://127.0.0.1:{port}");

        public static ProxyClient UseReqableSocks(int port = 9000) =>
            Parse($"socks5://127.0.0.1:{port}");
    }
}
