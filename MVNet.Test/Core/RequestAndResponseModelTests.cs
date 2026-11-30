using System.Net;
using System.Text;
using Xunit;

namespace MVNet.Test.Core
{
    /// <summary>
    /// What the client puts on the wire for a request (HTTP/1.1 text form and the header list shared by both
    /// protocols), and how the response model classifies a reply.
    /// </summary>
    public sealed class RequestAndResponseModelTests
    {
        private static string Headers(HttpRequest request, bool addConnectionClose = true)
            => string.Join("\n", request.CollectHeaders(addConnectionClose).Select(h => $"{h.Key}: {h.Value}"));

        // ---- request line -----------------------------------------------------------------------------------

        [Fact]
        public async Task GetRequest_HasTheExpectedWireFormat()
        {
            using var request = new HttpRequest("http://example.test/path/file?x=1&y=%20z") { Version = HttpVersion.Version11 };
            request.AddHeader("Accept", "*/*");

            var wire = Encoding.ASCII.GetString(await request.GetBytesAsync());

            Assert.StartsWith("GET /path/file?x=1&y=%20z HTTP/1.1\r\n", wire);
            Assert.Contains("\r\nHost: example.test\r\n", wire);
            Assert.Contains("\r\nAccept: */*\r\n", wire);
            Assert.Contains("\r\nConnection: Close\r\n", wire);
            Assert.EndsWith("\r\n\r\n", wire);
        }

        [Theory]
        [InlineData(2, 0, "HTTP/1.1")]
        [InlineData(1, 1, "HTTP/1.1")]
        [InlineData(1, 0, "HTTP/1.0")]
        public async Task TheHttp1WireVersion_IsNeverHigherThan11(int major, int minor, string expected)
        {
            using var request = new HttpRequest("http://example.test/") { Version = new Version(major, minor) };

            var wire = Encoding.ASCII.GetString(await request.GetBytesAsync());

            Assert.Contains($" {expected}\r\n", wire.Split("\r\n")[0] + "\r\n");
        }

        [Fact]
        public async Task AbsoluteUriInTheFirstLine_IsUsedForForwardProxies()
        {
            using var request = new HttpRequest("http://example.test/a?b=1")
            {
                Version = HttpVersion.Version11,
                AbsoluteUriInFirstLine = true
            };

            var wire = Encoding.ASCII.GetString(await request.GetBytesAsync());

            Assert.StartsWith("GET http://example.test/a?b=1 HTTP/1.1\r\n", wire);
        }

        [Theory]
        [InlineData("GET")]
        [InlineData("POST")]
        [InlineData("PUT")]
        [InlineData("DELETE")]
        [InlineData("PATCH")]
        [InlineData("HEAD")]
        [InlineData("OPTIONS")]
        public async Task EveryMethod_IsWrittenVerbatim(string method)
        {
            using var request = new HttpRequest("http://example.test/") { Method = new HttpMethod(method), Version = HttpVersion.Version11 };

            var wire = Encoding.ASCII.GetString(await request.GetBytesAsync());

            Assert.StartsWith($"{method} / HTTP/1.1\r\n", wire);
        }

        [Fact]
        public async Task PostBody_IsAppendedAfterTheHeaders_WithItsLength()
        {
            using var request = new HttpRequest("http://example.test/submit")
            {
                Method = HttpMethod.Post,
                Version = HttpVersion.Version11,
                Content = new StringContent("name=value", Encoding.UTF8, "application/x-www-form-urlencoded")
            };

            var wire = Encoding.UTF8.GetString(await request.GetBytesAsync());

            Assert.Contains("Content-Type: application/x-www-form-urlencoded", wire);
            Assert.Contains("Content-Length: 10", wire);
            Assert.EndsWith("\r\n\r\nname=value", wire);
        }

        // ---- Host and Connection ----------------------------------------------------------------------------

        [Theory]
        [InlineData("http://example.test/", "example.test")]
        [InlineData("https://example.test/", "example.test")]
        [InlineData("http://example.test:8080/", "example.test:8080")]
        [InlineData("https://example.test:8443/", "example.test:8443")]
        public void HostHeader_IncludesThePortOnlyWhenItIsNotTheDefault(string url, string expected)
        {
            using var request = new HttpRequest(url);

            Assert.Contains($"Host: {expected}", Headers(request));
        }

        [Fact]
        public void AUserHost_ReplacesTheDefault_AndAppearsOnce()
        {
            using var request = new HttpRequest("http://127.0.0.1:9/");
            request.AddHeader("host", "virtual.test");

            var headers = request.CollectHeaders(true).Where(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)).ToList();

            Assert.Equal("virtual.test", headers.Single().Value);
        }

        [Fact]
        public void ConnectionClose_IsAddedByDefaultOnlyForHttp1_AndNotWhenTheUserChoseAnother()
        {
            using var plain = new HttpRequest("http://example.test/");
            using var keepAlive = new HttpRequest("http://example.test/");
            keepAlive.AddHeader("Connection", "keep-alive");

            Assert.Contains("Connection: Close", Headers(plain, addConnectionClose: true));
            Assert.True(!Headers(plain, addConnectionClose: false).Contains("Connection"));
            Assert.Contains("Connection: keep-alive", Headers(keepAlive));
            Assert.True(!Headers(keepAlive).Contains("Connection: Close"));
            Assert.True(!plain.RequestsKeepAlive());
            Assert.True(keepAlive.RequestsKeepAlive());
        }

        [Fact]
        public void HeaderExists_IsCaseInsensitive_AndReportsTheStoredName()
        {
            using var request = new HttpRequest("http://example.test/");
            request.AddHeader("X-Token", "1");

            Assert.True(request.HeaderExists("x-token", out var actual));
            Assert.Equal("X-Token", actual);
            Assert.True(!request.HeaderExists("missing", out _));
        }

        // ---- cookies ----------------------------------------------------------------------------------------

        [Fact]
        public void StoredCookies_AreSentInOneCookieHeader()
        {
            using var request = new HttpRequest("https://www.example.test/shop");
            request.Cookies.Set(request.Uri, "a=1; Path=/");
            request.Cookies.Set(request.Uri, "b=2; Path=/");

            var cookie = request.CollectHeaders(true).Single(h => h.Key == "Cookie").Value;

            Assert.Contains("a=1", cookie);
            Assert.Contains("b=2", cookie);
        }

        [Fact]
        public void NoStoredCookies_MeansNoCookieHeader()
        {
            using var request = new HttpRequest("https://www.example.test/");

            Assert.True(!request.CollectHeaders(true).Any(h => h.Key == "Cookie"));
        }

        [Fact]
        public void AddCookie_ScopesTheCookieToTheRequestHost()
        {
            using var request = new HttpRequest("https://www.example.test/");
            request.AddCookie("k", "v");

            Assert.Contains("k=v", request.CollectHeaders(true).Single(h => h.Key == "Cookie").Value);
        }

        // ---- response model ---------------------------------------------------------------------------------

        [Theory]
        [InlineData(301)]
        [InlineData(302)]
        [InlineData(303)]
        [InlineData(307)]
        [InlineData(308)]
        public void RedirectStatusesWithALocation_AreRedirects(int status)
        {
            using var response = new HttpResponse { StatusCode = (HttpStatusCode)status };
            response.Headers["Location"] = "/next";

            Assert.True(response.HasRedirect);
            Assert.Equal("/next", response.Location);
        }

        [Theory]
        [InlineData(200)]
        [InlineData(404)]
        [InlineData(500)]
        public void OrdinaryResponses_AreNotRedirects(int status)
        {
            using var response = new HttpResponse { StatusCode = (HttpStatusCode)status };

            Assert.True(!response.HasRedirect);
        }

        [Fact]
        public void IsOK_OnlyForStatus200()
        {
            using var ok = new HttpResponse { StatusCode = HttpStatusCode.OK };
            using var created = new HttpResponse { StatusCode = HttpStatusCode.Created };

            Assert.True(ok.IsOK);
            Assert.True(!created.IsOK);
        }

        [Fact]
        public void ResponseHeaderIndexer_IsCaseInsensitive()
        {
            using var response = new HttpResponse();
            response.Headers["Content-Type"] = "text/html";

            Assert.Equal("text/html", response["content-type"]);
        }
    }
}
