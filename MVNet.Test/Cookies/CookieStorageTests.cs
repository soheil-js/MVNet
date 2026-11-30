using Xunit;

namespace MVNet.Test.Cookies
{
    /// <summary>
    /// The cookie jar decides what a redirect chain or a series of requests sends back to a server. Scope (host,
    /// path, secure), replacement, deletion and persistence all have to behave like a browser's jar.
    /// </summary>
    public sealed class CookieStorageTests
    {
        private static readonly Uri Site = new("https://www.example.test/shop/cart");

        [Fact]
        public void SetCookie_IsStoredAndSentBack()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "session=abc123; Path=/");

            Assert.True(jar.Contains(Site, "session"));
            Assert.Equal("session=abc123", jar.GetCookieHeader(Site));
            Assert.Equal(1, jar.Count);
        }

        [Fact]
        public void SeveralCookies_AreAllSentInOneHeader()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "a=1; Path=/");
            jar.Set(Site, "b=2; Path=/");
            jar.Set(Site, "c=3; Path=/");

            var header = jar.GetCookieHeader(Site);

            Assert.Contains("a=1", header);
            Assert.Contains("b=2", header);
            Assert.Contains("c=3", header);
            Assert.Equal(3, jar.Count);
        }

        [Fact]
        public void SameNameDomainAndPath_ReplacesTheValue()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "token=old; Path=/");
            jar.Set(Site, "token=new; Path=/");

            Assert.Equal(1, jar.Count);
            Assert.Equal("token=new", jar.GetCookieHeader(Site));
        }

        [Fact]
        public void SameNameOnADifferentPath_IsAnotherCookie()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "token=root; Path=/");
            jar.Set(Site, "token=shop; Path=/shop");

            Assert.Equal(2, jar.Count);
        }

        [Fact]
        public void PathScope_IsHonored()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "admin=1; Path=/admin");

            Assert.True(!jar.Contains(new Uri("https://www.example.test/"), "admin"));
            Assert.True(jar.Contains(new Uri("https://www.example.test/admin/panel"), "admin"));
        }

        [Fact]
        public void HostOnlyCookie_IsNotSentToAnotherSite()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "a=1; Path=/");

            Assert.Equal("", jar.GetCookieHeader(new Uri("https://other.test/shop")));
        }

        [Fact]
        public void DomainCookie_IsSentToSubdomains()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "shared=1; Domain=example.test; Path=/");

            Assert.True(jar.Contains(new Uri("https://api.example.test/x"), "shared"));
            Assert.True(!jar.Contains(new Uri("https://example.org/x"), "shared"));
        }

        [Fact]
        public void SecureCookie_IsNotSentOverPlainHttp()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "sid=1; Path=/; Secure");

            Assert.True(jar.Contains(new Uri("https://www.example.test/"), "sid"));
            Assert.True(!jar.Contains(new Uri("http://www.example.test/"), "sid"));
        }

        [Fact]
        public void HttpOnlyAndSameSiteAttributes_DoNotBreakParsing()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "sid=xyz; Path=/; HttpOnly; Secure; SameSite=Lax");

            Assert.Equal("sid=xyz", jar.GetCookieHeader(Site));
        }

        [Fact]
        public void ACookieSetToAnEmptyValue_DeletesTheStoredOne()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "sid=1; Path=/");
            jar.Set(Site, "sid=; Path=/");

            Assert.True(!jar.Contains(Site, "sid"));
            Assert.Equal(0, jar.Count);
        }

        [Fact]
        public void ACookieThatIsAlreadyExpired_IsNotStored()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "old=1; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT");

            Assert.Equal(0, jar.Count);
        }

        [Fact]
        public void ACookieWithAFutureExpiry_IsStored()
        {
            var jar = new CookieStorage();
            var expires = DateTime.UtcNow.AddDays(3).ToString("R");

            jar.Set(Site, $"long=1; Path=/; Expires={expires}");

            Assert.True(jar.Contains(Site, "long"));
        }

        [Fact]
        public void Remove_ByName_ByUri_AndClear_DeleteCookies()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "a=1; Path=/");
            jar.Set(Site, "b=2; Path=/");
            jar.Set(new Uri("https://other.test/"), "c=3; Path=/");

            jar.Remove(Site, "a");
            Assert.True(!jar.Contains(Site, "a"));
            Assert.True(jar.Contains(Site, "b"));

            jar.Remove(Site);
            Assert.True(!jar.Contains(Site, "b"));
            Assert.True(jar.Contains(new Uri("https://other.test/"), "c"));

            jar.Clear();
            Assert.Equal(0, jar.Count);
        }

        [Fact]
        public void ValueWithSpecialCharacters_RoundTripsThroughGetCookieHeader()
        {
            var jar = new CookieStorage();

            jar.Set(Site, "NID=511=AbC_d-e/f+g==; Path=/");

            Assert.Equal("NID=511=AbC_d-e/f+g==", jar.GetCookieHeader(Site));
        }

        [Fact]
        public void SetByNameValueAndDomain_CreatesAHostCookie()
        {
            var jar = new CookieStorage();

            jar.Set("manual", "yes", "www.example.test");

            Assert.True(jar.Contains(Site, "manual"));
        }

        [Fact]
        public void ToBytesAndFromBytes_PreserveTheCookiesAndTheSettings()
        {
            var jar = new CookieStorage { IgnoreInvalidCookie = true, EscapeValuesOnReceive = false };

            jar.Set(Site, "a=1; Path=/shop");
            jar.Set(Site, "b=two; Path=/; Secure");

            var restored = CookieStorage.FromBytes(jar.ToBytes());

            Assert.Equal(2, restored.Count);
            Assert.True(restored.Contains(Site, "a"));
            Assert.True(restored.Contains(Site, "b"));
            Assert.True(restored.IgnoreInvalidCookie);
            Assert.True(!restored.EscapeValuesOnReceive);
        }

        [Fact]
        public void SaveToFileAndLoadFromFile_RoundTrip()
        {
            var path = Path.Combine(Path.GetTempPath(), $"mvnet-cookies-{Guid.NewGuid():N}.json");

            try
            {
                var jar = new CookieStorage();
                jar.Set(Site, "persist=me; Path=/");

                jar.SaveToFile(path);
                var loaded = CookieStorage.LoadFromFile(path);

                Assert.Equal("persist=me", loaded.GetCookieHeader(Site));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void TwoStorages_AreIsolatedFromEachOther()
        {
            var first = new CookieStorage();
            var second = new CookieStorage();

            first.Set(Site, "a=1; Path=/");

            Assert.Equal(0, second.Count);
        }
    }
}
