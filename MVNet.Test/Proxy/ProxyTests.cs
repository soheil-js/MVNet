using System.Net;
using System.Text;
using Xunit;

namespace MVNet.Test.Proxy
{
    /// <summary>
    /// Proxy support: URL parsing and end-to-end tunnels. The proxy server authenticates the handshake and then pipes
    /// the bytes to a real server, so a request only succeeds when both the handshake and the tunnel are correct.
    /// </summary>
    public sealed class ProxyTests
    {
        private static HttpRequest NewRequest(string url, Version version)
            => new(url) { Version = version };

        private static async Task<(int Status, string Body, Version Version)> SendAsync(FetchClient client, HttpRequest request)
        {
            using var response = await client.SendAsync(request).WithinAsync("the request through the proxy did not complete");

            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response.Version);
        }

        // ---- parsing ----------------------------------------------------------------------------------------

        [Theory]
        [InlineData("http://10.0.0.1:3128", typeof(HttpProxyClient), "10.0.0.1", 3128)]
        [InlineData("socks4://10.0.0.2:1080", typeof(Socks4ProxyClient), "10.0.0.2", 1080)]
        [InlineData("socks4a://proxy.test:1081", typeof(Socks4aProxyClient), "proxy.test", 1081)]
        [InlineData("socks5://proxy.test:9050", typeof(Socks5ProxyClient), "proxy.test", 9050)]
        public void Parse_CreatesTheClientOfTheScheme_WithHostAndPort(string url, Type expected, string host, int port)
        {
            var client = ProxyClient.Parse(url);

            Assert.Equal(expected, client.GetType());
            Assert.Equal(host, client.Settings.Host);
            Assert.Equal(port, client.Settings.Port);
        }

        [Fact]
        public void Parse_PassesTheCredentialsOn()
        {
            var credentials = new NetworkCredential("user", "secret");

            var client = ProxyClient.Parse("socks5://proxy.test:1080", credentials);

            Assert.Same(credentials, client.Settings.Credentials);
        }

        [Fact]
        public void Parse_ASchemeWithoutAnExplicitPort_UsesTheDefaultOfTheUri()
        {
            var client = ProxyClient.Parse("http://proxy.test");

            Assert.Equal(80, client.Settings.Port);
        }

        [Fact]
        public void Parse_AzadiProxy_DecodesItsHexEncodedParameters()
        {
            var client = ProxyClient.Parse($"ap://{AzadiHost("proxy.test", "4443", "s3cret")}");

            Assert.IsType<AzadiProxyClient>(client);
            Assert.Equal("proxy.test", client.Settings.Host);
            Assert.Equal(4443, client.Settings.Port);
        }

        [Fact]
        public void Parse_AnAzadiProxyWithoutAllThreeParts_IsAProxyException()
        {
            Assert.Throws<ProxyException>(() => ProxyClient.Parse($"ap://{AzadiHost("proxy.test")}"));
        }

        [Fact]
        public void Parse_AnAzadiProxyThatIsNotHex_IsAProxyException()
        {
            Assert.Throws<ProxyException>(() => ProxyClient.Parse("ap://nothex"));
        }

        /// <summary>The host of an <c>ap://</c> URL: a hex encoded BinaryWriter list (count, then the strings).</summary>
        private static string AzadiHost(params string[] parts)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(parts.Length);

                foreach (var part in parts)
                {
                    writer.Write(part);
                }
            }

            return Convert.ToHexString(stream.ToArray());
        }

        // ---- end to end -------------------------------------------------------------------------------------

        [Fact]
        public async Task Socks5_TunnelsAnHttp11Request()
        {
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(ProxyProtocol.Socks5);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));
            using var request = NewRequest(target.Url("/through/socks?x=1"), HttpVersion.Version11);

            var (status, body, _) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal("GET /through/socks?x=1", body);
            Assert.Equal(1, proxy.AcceptedConnections);
            Assert.Contains(proxy.HandshakeSnapshot, line => line.StartsWith("connect 127.0.0.1:", StringComparison.Ordinal));
            Assert.Equal($"127.0.0.1:{target.Port}", target.Single().Header("Host"));
        }

        [Fact]
        public async Task HttpConnect_TunnelsAnHttp11Request()
        {
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));
            using var request = NewRequest(target.Url("/through/connect"), HttpVersion.Version11);

            var (status, body, _) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal("GET /through/connect", body);
            Assert.Contains(proxy.HandshakeSnapshot, line => line.StartsWith("CONNECT 127.0.0.1:", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task APostBody_TravelsThroughTheTunnelIntact(bool socks5)
        {
            var protocol = socks5 ? ProxyProtocol.Socks5 : ProxyProtocol.HttpConnect;
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(protocol);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));
            var payload = new byte[300_000];
            new Random(5).NextBytes(payload);

            using var request = new HttpRequest(target.Url("/upload"))
            {
                Version = HttpVersion.Version11,
                Method = HttpMethod.Post,
                Content = new ByteArrayContent(payload)
            };

            await SendAsync(client, request);

            Assert.Equal(payload, target.Single().Body);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Http2_RunsInsideTheTunnel(bool socks5)
        {
            var protocol = socks5 ? ProxyProtocol.Socks5 : ProxyProtocol.HttpConnect;
            await using var target = new RecordingHttp2Server();
            await using var proxy = new ProxyTestServer(protocol);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));
            using var request = NewRequest(target.Url("/h2/tunnel"), HttpVersion.Version20);

            var (status, body, version) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal("GET /h2/tunnel", body);
            Assert.Equal(new Version(2, 0), version);
        }

        [Fact]
        public async Task ConcurrentHttp2Requests_ShareASingleTunnel()
        {
            await using var target = new RecordingHttp2Server();
            await using var proxy = new ProxyTestServer(ProxyProtocol.Socks5);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            var bodies = await Task.WhenAll(Enumerable.Range(0, 40).Select(async i =>
            {
                using var request = NewRequest(target.Url($"/p/{i}"), HttpVersion.Version20);

                return (await SendAsync(client, request)).Body;
            })).WithinAsync("multiplexing through the tunnel deadlocked");

            Assert.Equal(Enumerable.Range(0, 40).Select(i => $"GET /p/{i}").ToArray(), bodies);
            Assert.Equal(1, proxy.AcceptedConnections);
            Assert.Equal(1, target.AcceptedConnections);
        }

        [Fact]
        public async Task ConcurrentHttp11Requests_EachUseTheirOwnTunnel()
        {
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect);
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            var bodies = await Task.WhenAll(Enumerable.Range(0, 30).Select(async i =>
            {
                using var request = NewRequest(target.Url($"/c/{i}"), HttpVersion.Version11);

                return (await SendAsync(client, request)).Body;
            })).WithinAsync("parallel tunnels deadlocked");

            Assert.Equal(Enumerable.Range(0, 30).Select(i => $"GET /c/{i}").ToArray(), bodies);
        }

        [Fact]
        public async Task HttpConnect_ARepliesThatArrivesInTinyPieces_IsHandled()
        {
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect)
            {
                SplitWriteSize = 4,
                SplitWriteDelay = TimeSpan.FromMilliseconds(15)
            };
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));
            using var request = NewRequest(target.Url("/split"), HttpVersion.Version11);

            var (status, body, _) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal("GET /split", body);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AProxyThatRejectsTheConnection_SurfacesAProxyException(bool socks5)
        {
            var protocol = socks5 ? ProxyProtocol.Socks5 : ProxyProtocol.HttpConnect;
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(protocol) { RejectConnect = true };
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url)) { MaxAutomaticRetries = 0 };
            using var request = NewRequest(target.Url("/"), HttpVersion.Version11);

            await Assert.ThrowsAsync<ProxyException>(async () => await client.SendAsync(request));

            Assert.Equal(0, target.Requests.Count);
        }

        [Fact]
        public async Task AProxyThatNeverAnswersTheHandshake_IsBoundedByTheConnectTimeout()
        {
            await using var target = new RecordingHttp1Server();
            await using var proxy = new ProxyTestServer(ProxyProtocol.Socks5) { StallHandshake = true };
            using var client = new FetchClient(ProxyClient.Parse(proxy.Url)) { ConnectTimeout = TimeSpan.FromMilliseconds(500) };
            using var request = NewRequest(target.Url("/"), HttpVersion.Version11);

            await Assert.ThrowsAnyAsync<TimeoutException>(async () => await client.SendAsync(request)
                .WithinAsync("the proxy handshake was not bounded by ConnectTimeout"));
        }

        [Fact]
        public async Task HttpsThroughAProxy_StillValidatesTheOriginCertificate()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var target = new Http1TestServer { Certificate = certificate };
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect);

            using (var strict = new FetchClient(ProxyClient.Parse(proxy.Url)) { MaxAutomaticRetries = 0 })
            {
                using var request = NewRequest(target.Url("/bytes/9"), HttpVersion.Version11);

                await Assert.ThrowsAnyAsync<ProxyException>(async () => await strict.SendAsync(request));
            }

            using var trusting = new FetchClient(ProxyClient.Parse(proxy.Url))
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var second = NewRequest(target.Url("/bytes/9"), HttpVersion.Version11);

            var (status, body, _) = await SendAsync(trusting, second);

            Assert.Equal(200, status);
            Assert.Equal(9, body.Length);
        }

        [Fact]
        public async Task ANoProxyClient_ConnectsDirectly()
        {
            await using var target = new RecordingHttp1Server();
            using var client = new FetchClient(new NoProxyClient());
            using var request = NewRequest(target.Url("/direct"), HttpVersion.Version11);

            var (status, body, _) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal("GET /direct", body);
        }
    }
}
