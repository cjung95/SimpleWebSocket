// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Jung.SimpleWebSocket.Wrappers
{
    /// <summary>
    /// A stream wrapper for an authenticated <see cref="SslStream"/>.
    /// </summary>
    /// <param name="stream">The authenticated TLS stream.</param>
    internal sealed class TlsStreamWrapper(SslStream stream) : StreamWrapper(stream)
    {
        /// <summary>
        /// The certificate of the peer, or <c>null</c> if the peer did not present one.
        /// </summary>
        public X509Certificate? RemoteCertificate => stream.RemoteCertificate;
    }
}
