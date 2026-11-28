using System.Net;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// End-to-end proxy tests: the client talks to <see cref="ProxyTestServer"/>, which authenticates the handshake
    /// and then tunnels the bytes to a real <see cref="Http1TestServer"/>. A request can only succeed if both the
    /// handshake and the tunnel are correct.
    /// </summary>
    public sealed class ProxyTests
    {
        [Fact]
        public async Task Socks5Proxy_TunnelsTheRequest()
        {
            await using var target = new Http1TestServer();
            await using var proxy = new ProxyTestServer(ProxyProtocol.Socks5);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            var (status, body) = await client.SendAndReadAsync(new Uri(target.Url("/bytes/11")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(11, body.Length, "body length");
            TestAssert.Equal(1, proxy.AcceptedConnections, "connections to the proxy");
            TestAssert.True(
                proxy.HandshakeSnapshot.Any(line => line.StartsWith("connect 127.0.0.1:", StringComparison.Ordinal)),
                "the proxy did not receive a SOCKS5 CONNECT request");
        }

        [Fact]
        public async Task HttpConnectProxy_TunnelsTheRequest()
        {
            await using var target = new Http1TestServer();
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            var (status, body) = await client.SendAndReadAsync(new Uri(target.Url("/bytes/13")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(13, body.Length, "body length");
            TestAssert.True(
                proxy.HandshakeSnapshot.Any(line => line.StartsWith("CONNECT 127.0.0.1:", StringComparison.Ordinal)),
                "the proxy did not receive a CONNECT request");
        }

        [Fact]
        public async Task HttpProxyRejectingConnect_SurfacesAProxyException()
        {
            await using var target = new Http1TestServer();
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect) { RejectConnect = true };
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(target.Url("/bytes/5"), HttpVersion.Version11));
        }

        [Fact]
        public async Task Socks5ProxyRejectingConnect_SurfacesAProxyException()
        {
            await using var target = new Http1TestServer();
            await using var proxy = new ProxyTestServer(ProxyProtocol.Socks5) { RejectConnect = true };
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(target.Url("/bytes/5"), HttpVersion.Version11));
        }

        [Fact(Skip = "Known defect (audit F16): Socks5ProxyClient reads the fixed size handshake reply with a single " +
                     "ReadAsync and treats the still default 0 byte as success. " +
                     "Unskip when every proxy handshake reply is read with ReadExactly.")]
        public async Task Socks5Proxy_SplitHandshakeReply_IsHandled()
        {
            await using var target = new Http1TestServer();
            await using var proxy = new ProxyTestServer(ProxyProtocol.Socks5)
            {
                SplitWriteSize = 1,
                SplitWriteDelay = TimeSpan.FromMilliseconds(15)
            };

            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            var (status, body) = await client.SendAndReadAsync(new Uri(target.Url("/bytes/7")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(7, body.Length, "body length");
        }

        [Fact(Skip = "Known defect (audit F16): HttpProxyClient stops reading as soon as DataAvailable is false and " +
                     "its timeout comes from the synchronous ReadTimeout, so a segmented CONNECT reply is misparsed. " +
                     "Unskip when the CONNECT reply is read until the end of the header block.")]
        public async Task HttpConnectProxy_SplitHandshakeReply_IsHandled()
        {
            await using var target = new Http1TestServer();
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect)
            {
                SplitWriteSize = 4,
                SplitWriteDelay = TimeSpan.FromMilliseconds(15)
            };

            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            var (status, body) = await client.SendAndReadAsync(new Uri(target.Url("/bytes/9")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(9, body.Length, "body length");
        }

        [Fact(Skip = "Known defect (audit F16): ProxyClient.Parse returns NoProxyClient for an unknown scheme, so the " +
                     "requests silently bypass the proxy instead of failing. " +
                     "Unskip when an unsupported proxy scheme throws.")]
        public void UnsupportedProxyScheme_FailsClosed()
        {
            Assert.ThrowsAny<Exception>(() => ProxyClient.Parse("https://127.0.0.1:8080"));
        }
    }
}
