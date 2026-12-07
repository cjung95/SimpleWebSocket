// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Creates self-signed certificates for the TLS tests.
    /// </summary>
    internal static class TestCertificates
    {
        /// <summary>
        /// Creates a self-signed certificate that is valid for the given DNS name and for 127.0.0.1.
        /// </summary>
        /// <param name="dnsName">The DNS name of the certificate.</param>
        /// <returns>A certificate with a private key that the Windows TLS stack can use.</returns>
        internal static X509Certificate2 Create(string dnsName = "localhost")
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest($"CN={dnsName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dnsName);
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], critical: false));

            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            // SChannel can not use an ephemeral key as server credential, so it is exported and loaded again.
            return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        }
    }
}
