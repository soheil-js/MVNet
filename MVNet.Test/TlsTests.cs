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

        [Fact(Skip = "Known defect (audit F1): FetchClient installs a callback that accepts every certificate by " +
                     "default, so a self signed certificate is accepted. " +
                     "Unskip when the default performs the platform validation.")]
        public async Task DefaultClient_RejectsASelfSignedCertificate()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));
        }

        [Fact(Skip = "Known defect (audit F1): the default callback ignores hostname mismatches. " +
                     "Unskip when the default performs the platform validation.")]
        public async Task DefaultClient_RejectsACertificateForAnotherHost()
        {
            using var certificate = TestCertificates.CreateSelfSignedForOtherHost();
            await using var server = new Http1TestServer { Certificate = certificate };

            using var client = new FetchClient();

            await TestAssert.ThrowsAnyAsync<ProxyException>(async () =>
                await client.GetAsync(server.Url("/bytes/9"), HttpVersion.Version11));
        }

        [Fact(Skip = "Known defect (audit F1): the default callback ignores the validity period. " +
                     "Unskip when the default performs the platform validation.")]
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
