using System.Net;
using System.Net.Security;
using Xunit;

namespace MVNet.Test
{
    /// <summary>
    /// TLS tests: certificate validation, ALPN negotiation and a full HTTP/2 exchange over TLS.
    /// <para>
    /// The certificates are generated in memory by <see cref="TestCertificates"/>, so these tests run offline on
    /// every operating system.
    /// </para>
    /// </summary>
    public sealed class TlsTests
    {
        [Fact]
        public async Task SelfSignedCertificate_IsAcceptedWithAnExplicitCallback()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };

            using var client = new FetchClient
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/bytes/9")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(9, body.Length, "body length");
        }

        [Fact]
        public async Task HttpsThroughAProxy_StillValidatesTheCertificate()
        {
            // Requirement: a tunnel must not bypass validation. The proxy only pipes bytes; the certificate that is
            // validated is the one of the origin server.
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            await using var proxy = new ProxyTestServer(ProxyProtocol.HttpConnect);

            using var client = new FetchClient(ProxyClient.Parse(proxy.Url));

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));

            // And with an explicit callback the same tunnel does carry the TLS session, so the failure above really
            // came from the validation and not from the proxy.
            using var trusting = new FetchClient(ProxyClient.Parse(proxy.Url))
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };

            var (status, body) = await trusting.SendAndReadAsync(new Uri(server.Url("/bytes/9")),
                HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code through the tunnel");
            TestAssert.Equal(9, body.Length, "body length through the tunnel");
        }

        [Fact]
        public async Task RejectingCallback_FailsTheRequest()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };

            using var client = new FetchClient
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => false
            };

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));
        }

        [Fact]
        public async Task Http11Request_WorksOverTls()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();

            // No ALPN advertised by the server: the client falls back to HTTP/1.1, which is what its request asks for.
            await using var server = new Http1TestServer
            {
                Certificate = certificate,
                TlsApplicationProtocols = null
            };

            using var client = new FetchClient
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };

            var (status, body) = await client.SendAndReadAsync(new Uri(server.Url("/bytes/6")), HttpVersion.Version11);

            TestAssert.Equal(200, status, "status code");
            TestAssert.Equal(6, body.Length, "body length");
        }

        [Fact]
        public async Task AlpnNegotiatesHttp2_AndMultiplexesOverTls()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http2TestServer { Certificate = certificate };

            using var client = new FetchClient
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };

            var tasks = Enumerable.Range(0, 10)
                .Select(_ => client.GetAsync(server.Url("/"), HttpVersion.Version20))
                .ToArray();

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));

            TestAssert.Equal(10, server.CompletedRequests, "streams that reached the server");
            TestAssert.Equal(1, server.AcceptedConnections, "the streams did not share a single TLS connection");
        }

        /// <summary>
        /// The positive half of the default validation: a certificate that chains to a real root is accepted. A local
        /// server cannot offer one without installing a test root in the trust store of the machine, so this test
        /// talks to a public host and is opt-in, exactly like the other internet test.
        /// </summary>
        [Fact]
        public async Task DefaultClient_AcceptsAValidCertificate()
        {
            if (Environment.GetEnvironmentVariable("MVNET_TEST_NETWORK") != "1")
            {
                Assert.Skip("set MVNET_TEST_NETWORK=1 to run the internet test");
            }

            using var client = new FetchClient();

            var (status, _) = await client.GetAsync("https://example.com/", HttpVersion.Version11);
            TestAssert.Equal(200, status, "status code");
        }

        [Fact]
        public async Task DefaultClient_RejectsASelfSignedCertificate()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));
        }

        [Fact]
        public async Task DefaultClient_RejectsACertificateForAnotherHost()
        {
            using var certificate = TestCertificates.CreateSelfSignedForOtherHost();
            await using var server = new Http1TestServer { Certificate = certificate };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));

            // The certificate is also untrusted, so the rejection above could come from the chain alone. Record what
            // the platform computed to prove that the name of the request host is really compared with the SANs.
            SslPolicyErrors reported = SslPolicyErrors.None;

            using var recording = new FetchClient
            {
                ServerCertificateCustomValidationCallback = (_, _, _, errors) =>
                {
                    reported = errors;
                    return false;
                }
            };

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await recording.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));

            TestAssert.True(reported.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch),
                $"the platform did not report a host name mismatch (reported {reported})");
        }

        [Fact]
        public async Task DefaultClient_RejectsAnExpiredCertificate()
        {
            using var certificate = TestCertificates.CreateExpired();
            await using var server = new Http1TestServer { Certificate = certificate };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));
        }
    }
}
