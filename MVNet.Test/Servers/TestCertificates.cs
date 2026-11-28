using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace MVNet.Test
{
    /// <summary>
    /// Creates the certificates used by the TLS fixtures. Everything is generated in memory with
    /// <see cref="CertificateRequest"/>: no certificate store, no file and no <c>dotnet dev-certs</c> dependency, so
    /// the same code runs on Windows, Linux and macOS.
    /// </summary>
    internal static class TestCertificates
    {
        /// <summary>
        /// A self signed server certificate for <c>localhost</c> and <c>127.0.0.1</c> which is valid right now.
        /// It is not trusted by any machine, which is exactly what the validation tests need.
        /// </summary>
        public static X509Certificate2 CreateSelfSignedForLocalhost()
            => CreateSelfSigned("MVNet test server", ["localhost"], [IPAddress.Loopback]);

        /// <summary>
        /// A self signed certificate that is valid for a different host than the one the test connects to.
        /// </summary>
        public static X509Certificate2 CreateSelfSignedForOtherHost()
            => CreateSelfSigned("MVNet test server (other host)", ["not-the-server.test"], []);

        /// <summary>
        /// A certificate that expired before the test runs.
        /// </summary>
        public static X509Certificate2 CreateExpired()
            => CreateSelfSigned("MVNet test server (expired)", ["localhost"], [IPAddress.Loopback],
                DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddDays(-1));

        public static X509Certificate2 CreateSelfSigned(string commonName, string[] dnsNames, IPAddress[] ipAddresses,
            DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
        {
            using var rsa = RSA.Create(2048);

            var request = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            var alternativeNames = new SubjectAlternativeNameBuilder();

            foreach (var dnsName in dnsNames)
            {
                alternativeNames.AddDnsName(dnsName);
            }

            foreach (var ipAddress in ipAddresses)
            {
                alternativeNames.AddIpAddress(ipAddress);
            }

            request.CertificateExtensions.Add(alternativeNames.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1")], false)); // serverAuth

            using var generated = request.CreateSelfSigned(
                notBefore ?? DateTimeOffset.UtcNow.AddDays(-1),
                notAfter ?? DateTimeOffset.UtcNow.AddDays(30));

            // Round-trip through PKCS#12 so the returned certificate owns its private key. The instance returned by
            // CreateSelfSigned borrows the key of the RSA object above, and the TLS stack of the server authenticates
            // with a key handle that has to outlive this method; a disposed key makes the handshake fail with an
            // EOF on the client side. EphemeralKeySet is deliberately not used: Schannel (Windows) cannot use a key
            // that has no storage handle.
            var pfx = generated.Export(X509ContentType.Pfx);

            return X509CertificateLoader.LoadPkcs12(pfx, password: null, X509KeyStorageFlags.Exportable);
        }
    }
}
