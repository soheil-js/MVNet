using System.Net;
using System.Net.Security;
using MVNet.Protocols;
using MVNet.Protocols.Http1;
using MVNet.Protocols.Http2;
using Xunit;

namespace MVNet.Test.Core
{
    /// <summary>
    /// Which protocol a request uses is decided by the registry (version policy, ALPN, cleartext rules). The defaults
    /// of <see cref="FetchClient"/> are part of the contract too: they are what a user gets without configuration.
    /// </summary>
    public sealed class ProtocolRegistryAndClientDefaultsTests
    {
        [Fact]
        public void ADefaultClient_RegistersHttp2BeforeHttp11()
        {
            using var client = new FetchClient();

            Assert.Equal(new[] { 2, 1 }, client.Protocols.Handlers.Select(h => h.Version.Major).ToArray());
            Assert.NotNull(client.Protocols.Get<Http2ProtocolHandler>());
            Assert.NotNull(client.Protocols.Get<Http1ProtocolHandler>());
        }

        [Fact]
        public void Registering_AHandlerOfTheSameMajorVersion_ReplacesTheOldOne()
        {
            using var client = new FetchClient();
            var custom = new Http2ProtocolHandler(new Http2Options { MaxFrameSize = 32768 });

            client.Protocols.Register(custom);

            Assert.Equal(2, client.Protocols.Handlers.Count);
            Assert.Same(custom, client.Protocols.Get<Http2ProtocolHandler>());
        }

        [Fact]
        public void Unregister_RemovesAProtocol_AndReportsWhetherItWasThere()
        {
            using var client = new FetchClient();

            Assert.True(client.Protocols.Unregister(2));
            Assert.True(!client.Protocols.Unregister(2));
            Assert.Equal(1, client.Protocols.Handlers.Count);
        }

        [Theory]
        [InlineData(1, 1, HttpVersionPolicy.RequestVersionOrLower, new[] { 1 })]
        [InlineData(2, 0, HttpVersionPolicy.RequestVersionOrLower, new[] { 2, 1 })]
        [InlineData(1, 1, HttpVersionPolicy.RequestVersionOrHigher, new[] { 2, 1 })]
        [InlineData(1, 1, HttpVersionPolicy.RequestVersionExact, new[] { 1 })]
        [InlineData(2, 0, HttpVersionPolicy.RequestVersionExact, new[] { 2 })]
        public void VersionPolicy_DecidesTheCandidateProtocols(int major, int minor, HttpVersionPolicy policy, int[] expected)
        {
            using var client = new FetchClient();

            var candidates = client.Protocols.GetCandidates(new Version(major, minor), policy);

            Assert.Equal(expected, candidates.Select(c => c.Version.Major).ToArray());
        }

        [Fact]
        public void NoMatchingProtocol_IsReportedClearly()
        {
            using var client = new FetchClient();
            client.Protocols.Unregister(2);

            Assert.Throws<NotSupportedException>(() =>
                client.Protocols.GetCandidates(new Version(2, 0), HttpVersionPolicy.RequestVersionExact));
        }

        [Fact]
        public void Alpn_IsOfferedOnlyWhenHttp2IsACandidate()
        {
            using var client = new FetchClient();

            var onlyHttp1 = client.Protocols.GetCandidates(new Version(1, 1), HttpVersionPolicy.RequestVersionOrLower);
            var both = client.Protocols.GetCandidates(new Version(2, 0), HttpVersionPolicy.RequestVersionOrLower);

            Assert.Null(client.Protocols.GetAlpnProtocols(onlyHttp1));

            var offered = client.Protocols.GetAlpnProtocols(both)!;

            // HTTP/2 is preferred, HTTP/1.1 stays on the list as the fallback of servers without h2.
            Assert.Equal(new[] { "h2", "http/1.1" }, offered.Select(p => System.Text.Encoding.ASCII.GetString(p.Protocol.Span)).ToArray());
        }

        [Fact]
        public void Tls_UsesTheProtocolTheServerNegotiated()
        {
            using var client = new FetchClient();
            var candidates = client.Protocols.GetCandidates(new Version(2, 0), HttpVersionPolicy.RequestVersionOrLower);

            var h2 = client.Protocols.Select(candidates, new Version(2, 0), isTls: true, SslApplicationProtocol.Http2);
            var none = client.Protocols.Select(candidates, new Version(2, 0), isTls: true, default);

            Assert.IsType<Http2ProtocolHandler>(h2);
            Assert.IsType<Http1ProtocolHandler>(none);
        }

        [Fact]
        public void Tls_AnUnexpectedAlpnProtocol_IsRefused()
        {
            using var client = new FetchClient();
            var candidates = client.Protocols.GetCandidates(new Version(2, 0), HttpVersionPolicy.RequestVersionOrLower);

            Assert.Throws<NotSupportedException>(() =>
                client.Protocols.Select(candidates, new Version(2, 0), true, SslApplicationProtocol.Http3));
        }

        [Fact]
        public void Cleartext_Http2IsPriorKnowledge_Http11StaysHttp11()
        {
            using var client = new FetchClient();

            var h2Candidates = client.Protocols.GetCandidates(new Version(2, 0), HttpVersionPolicy.RequestVersionOrLower);
            var h1Candidates = client.Protocols.GetCandidates(new Version(1, 1), HttpVersionPolicy.RequestVersionOrLower);

            Assert.IsType<Http2ProtocolHandler>(
                client.Protocols.Select(h2Candidates, new Version(2, 0), isTls: false, default));
            Assert.IsType<Http1ProtocolHandler>(
                client.Protocols.Select(h1Candidates, new Version(1, 1), isTls: false, default));
        }

        [Fact]
        public void HandlerMetadata_IsConsistent()
        {
            var h1 = new Http1ProtocolHandler();
            var h2 = new Http2ProtocolHandler();

            Assert.Equal(new Version(1, 1), h1.Version);
            Assert.Equal(new Version(2, 0), h2.Version);
            Assert.Equal("h2", h2.AlpnId);
            Assert.True(h1.SupportsCleartext);
            Assert.True(h2.SupportsCleartext);
        }

        [Fact]
        public void ClientDefaults_AreTheDocumentedOnes()
        {
            using var client = new FetchClient();

            Assert.True(client.AllowAutoRedirect);
            Assert.Equal(8, client.MaxNumberOfRedirects);
            Assert.True(client.ReadResponseContent);
            Assert.Equal(3, client.MaxAutomaticRetries);
            Assert.Equal(TimeSpan.FromSeconds(5), client.ConnectTimeout);
            Assert.Equal(TimeSpan.FromSeconds(10), client.ReadWriteTimeOut);
            Assert.Equal(Timeout.InfiniteTimeSpan, client.RequestTimeout);
            Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, client.VersionPolicy);
            Assert.Equal(64, client.ConnectionPool.MaxConnectionsPerOrigin);
        }

        [Fact]
        public void Http2Defaults_MatchAModernClient()
        {
            var options = new Http2Options();

            Assert.Equal(16_384, options.MaxFrameSize);
            Assert.Equal(6_291_456, options.InitialStreamWindowSize);
            Assert.Equal(15_728_640, options.InitialConnectionWindowSize);
            Assert.Equal(new[] { ":method", ":authority", ":scheme", ":path" }, options.PseudoHeaderOrder.ToArray());
        }

        [Fact]
        public void ADisposedClient_RefusesNewRequests()
        {
            var client = new FetchClient();
            client.Dispose();
            client.Dispose(); // idempotent

            using var request = new HttpRequest("http://127.0.0.1:9/");

            Assert.ThrowsAny<ObjectDisposedException>(() => client.SendAsync(request).GetAwaiter().GetResult());
        }
    }
}
