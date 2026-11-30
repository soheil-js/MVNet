using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using Xunit;

namespace MVNet.Test.Tls
{
    /// <summary>
    /// TLS: certificate validation, ALPN negotiation and the protocol that results from it. Certificates are created in
    /// memory, so the tests run offline on every operating system.
    /// </summary>
    public sealed class TlsTests
    {
        private static HttpRequest NewRequest(string url, Version version)
            => new(url) { Version = version };

        private static async Task<(int Status, string Body, Version Version)> SendAsync(FetchClient client, HttpRequest request)
        {
            using var response = await client.SendAsync(request).WithinAsync("the TLS request did not complete");

            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response.Version);
        }

        /// <summary>
        /// The library reports a failed TLS handshake as a <see cref="ProxyException"/> ("Failed SSL connect") that
        /// carries the real <see cref="AuthenticationException"/> as its inner exception; this is the contract the
        /// tests pin down.
        /// </summary>
        private static async Task AssertTlsRejectedAsync(FetchClient client, HttpRequest request)
        {
            var error = await Assert.ThrowsAnyAsync<ProxyException>(async () => await client.SendAsync(request));

            Assert.IsAssignableFrom<AuthenticationException>(error.InnerException);
        }

        // ---- certificate validation ------------------------------------------------------------------------------

        [Fact]
        public async Task ASelfSignedCertificate_IsRejectedByDefault()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient { MaxAutomaticRetries = 0 };
            using var request = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);

            await AssertTlsRejectedAsync(client, request);
        }

        [Fact]
        public async Task ASelfSignedCertificate_IsAcceptedWhenTheCallbackSaysSo()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var request = NewRequest(server.Url("/bytes/9"), HttpVersion.Version11);

            var (status, body, version) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal(9, body.Length);
            Assert.Equal(new Version(1, 1), version);
        }

        [Fact]
        public async Task TheCallbackDecides_EvenWhenItRejectsAValidLookingConnection()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient
            {
                MaxAutomaticRetries = 0,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => false
            };
            using var request = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);

            await AssertTlsRejectedAsync(client, request);
        }

        [Fact]
        public async Task TheCallback_SeesTheServerCertificate_AndANameMismatchIsReported()
        {
            using var matching = TestCertificates.CreateSelfSignedForLocalhost();
            using var wrongHost = TestCertificates.CreateSelfSignedForOtherHost();

            SslPolicyErrors matchingErrors = default;
            SslPolicyErrors wrongHostErrors = default;
            string? subject = null;

            await using (var server = new Http1TestServer { Certificate = matching })
            {
                using var client = new FetchClient
                {
                    ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                    {
                        subject = certificate?.Subject;
                        matchingErrors = errors;

                        return true;
                    }
                };

                using var request = NewRequest(server.Url("/bytes/1"), HttpVersion.Version11);
                await SendAsync(client, request);
            }

            await using (var server = new Http1TestServer { Certificate = wrongHost })
            {
                using var client = new FetchClient
                {
                    ServerCertificateCustomValidationCallback = (_, _, _, errors) =>
                    {
                        wrongHostErrors = errors;

                        return true;
                    }
                };

                using var request = NewRequest(server.Url("/bytes/1"), HttpVersion.Version11);
                await SendAsync(client, request);
            }

            Assert.NotNull(subject);
            Assert.True(!matchingErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch),
                "the certificate of localhost must match the host 127.0.0.1");
            Assert.True(wrongHostErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch),
                "a certificate for another host must be reported as a name mismatch");
        }

        [Fact]
        public async Task AnExpiredCertificate_IsRejectedByDefault()
        {
            using var certificate = TestCertificates.CreateExpired();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient { MaxAutomaticRetries = 0 };
            using var request = NewRequest(server.Url("/bytes/5"), HttpVersion.Version11);

            await AssertTlsRejectedAsync(client, request);
        }

        [Fact]
        public async Task ARestrictedProtocolVersion_IsUsedForTheHandshake()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient
            {
                SslProtocols = SslProtocols.Tls12,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var request = NewRequest(server.Url("/bytes/3"), HttpVersion.Version11);

            var (status, _, _) = await SendAsync(client, request);

            Assert.Equal(200, status);
        }

        // ---- ALPN and protocol selection ------------------------------------------------------------------------

        [Fact]
        public async Task Http2OverTls_IsNegotiatedThroughAlpn()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new RecordingHttp2Server { Certificate = certificate };
            using var client = new FetchClient { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var request = NewRequest(server.Url("/secure?x=1"), HttpVersion.Version20);

            var (status, body, version) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal("GET /secure?x=1", body);
            Assert.Equal(new Version(2, 0), version);
            Assert.Equal("https", server.Single().Scheme);
        }

        [Fact]
        public async Task ConcurrentRequestsOverTls_ShareOneHttp2Connection()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new RecordingHttp2Server { Certificate = certificate };
            server.AsyncHandler = async request =>
            {
                await Task.Delay(100);
                return H2Reply.Ok(request.Path!);
            };
            using var client = new FetchClient { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };

            var bodies = await Task.WhenAll(Enumerable.Range(0, 30).Select(async i =>
            {
                using var request = NewRequest(server.Url($"/tls/{i}"), HttpVersion.Version20);

                return (await SendAsync(client, request)).Body;
            })).WithinAsync("TLS multiplexing deadlocked");

            Assert.Equal(Enumerable.Range(0, 30).Select(i => $"/tls/{i}").ToArray(), bodies);
            Assert.Equal(1, server.AcceptedConnections);
            Assert.True(server.MaxConcurrentStreams > 5);
        }

        [Fact]
        public async Task AServerWithoutAlpn_FallsBackToHttp11_ForAnHttp2Request()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var request = NewRequest(server.Url("/bytes/12"), HttpVersion.Version20);

            var (status, body, version) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal(12, body.Length);
            Assert.Equal(new Version(1, 1), version);
        }

        [Fact]
        public async Task AServerThatSelectsHttp11ThroughAlpn_IsServedWithHttp11()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer
            {
                Certificate = certificate,
                TlsApplicationProtocols = [SslApplicationProtocol.Http11]
            };
            using var client = new FetchClient { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var request = NewRequest(server.Url("/bytes/4"), HttpVersion.Version20);

            var (status, _, version) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal(new Version(1, 1), version);
        }

        [Fact]
        public async Task ExactHttp2_AgainstAnHttp11OnlyServer_IsRefusedInsteadOfDowngraded()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient
            {
                MaxAutomaticRetries = 0,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            using var request = NewRequest(server.Url("/bytes/4"), HttpVersion.Version20);

            await Assert.ThrowsAnyAsync<NotSupportedException>(async () => await client.SendAsync(request));
        }

        [Fact]
        public async Task Http11OverTls_ReusesTheConnectionWithKeepAlive()
        {
            using var certificate = TestCertificates.CreateSelfSignedForLocalhost();
            await using var server = new Http1TestServer { Certificate = certificate };
            using var client = new FetchClient { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };

            for (int i = 0; i < 5; i++)
            {
                using var request = NewRequest(server.Url("/bytes/3"), HttpVersion.Version11);
                request.AddHeader("Connection", "keep-alive");
                Assert.Equal(200, (await SendAsync(client, request)).Status);
            }

            Assert.Equal(1, server.AcceptedConnections);
        }

        [Fact]
        public async Task ACleartextHttp2Request_UsesPriorKnowledge()
        {
            await using var server = new RecordingHttp2Server();
            using var client = new FetchClient();
            using var request = NewRequest(server.Url("/h2c"), HttpVersion.Version20);

            var (status, body, version) = await SendAsync(client, request);

            Assert.Equal(200, status);
            Assert.Equal("GET /h2c", body);
            Assert.Equal(new Version(2, 0), version);
            Assert.Equal("http", server.Single().Scheme);
        }
    }
}
