using Jung.SimpleWebSocket.Contracts;
using System.Net;
using System.Net.Security;

namespace Jung.SimpleWebSocket.Models
{

    /// <summary>
    /// Options for the SimpleWebSocketServer.
    /// </summary>
    public class SimpleWebSocketServerOptions : SimpleWebSocketBaseOptions
    {

        /// <summary>
        /// The local IP address the server will bind to.
        /// 
        /// Common values:
        /// <list type="bullet">
        /// <item><description><see cref="IPAddress.Any"/> (0.0.0.0) - Listen on all network interfaces</description></item>
        /// <item><description><see cref="IPAddress.Loopback"/> (127.0.0.1) - Listen only on localhost (recommended when behind reverse proxy)</description></item>
        /// <item><description>Specific IP (e.g., 192.168.1.100) - Listen on specific interface only</description></item>
        /// </list>
        /// 
        /// Default: <see cref="IPAddress.Any"/> - allows the server to accept connections from any network interface when running as a standalone service.
        /// </summary>
        public IPAddress LocalIpAddress { get; set; } = IPAddress.Any;

        /// <summary>
        /// Gets or sets the port number on which the server will listen for incoming connections.
        /// 
        /// Considerations:
        /// <list type="bullet">
        /// <item><description>Well-known ports (0-1023): Typically require administrator privileges</description></item>
        /// <item><description>Registered ports (1024-49151): Common for applications</description></item>
        /// <item><description>Dynamic/private ports (49152-65535): Available for temporary use</description></item>
        /// </list>
        /// 
        /// When choosing a port:
        /// <list type="bullet">
        /// <item><description>Avoid ports used by common services (80, 443, 22, 21, 25, etc.)</description></item>
        /// <item><description>Check firewall rules to ensure the port is accessible</description></item>
        /// <item><description>Consider using ports above 1024 to avoid requiring elevated privileges</description></item>
        /// </list>
        /// 
        /// Use 0 to let the operating system pick a free port. The chosen port is available via <see cref="SimpleWebSocketServer.Port"/> once the server is started.
        /// 
        /// Default: 8080 - A common alternative HTTP port that typically doesn't require admin privileges.
        /// </summary>
        public int Port { get; set; } = 8080;

        private int _maxConnections;

        /// <summary>
        /// Maximum number of connections the server handles at the same time. Default 0, which means no limit.
        /// </summary>
        /// <remarks>
        /// Every accepted TCP connection counts, including those that have not finished the handshake yet. A connection over the limit
        /// is answered with <c>503 Service Unavailable</c> and closed.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 0.</exception>
        public int MaxConnections
        {
            get => _maxConnections;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _maxConnections = value;
            }
        }

        /// <summary>
        /// The origins that may open a WebSocket connection. Default empty, which allows every origin.
        /// </summary>
        /// <remarks>
        /// Browsers send an <c>Origin</c> header with every WebSocket handshake, and WebSocket connections are not covered by the same-origin
        /// policy. Without a check, any web page the user visits can open a connection to your server with the user's cookies
        /// (cross-site WebSocket hijacking). Set this when browsers connect to the server, for example
        /// <c>["https://app.example.com"]</c>. Each entry is the scheme, host and (if it is not the default) port, as the browser sends it; the comparison ignores
        /// case and a trailing slash. A request from another origin is answered with <c>403 Forbidden</c> before
        /// <see cref="IWebSocketServer.ClientUpgradeRequestReceivedAsync"/> is raised.
        /// <para>
        /// A request without an <c>Origin</c> header is allowed, because only browsers send it and other clients are not subject to the
        /// attack. Do not rely on this list to authenticate non-browser clients.
        /// </para>
        /// </remarks>
        public IList<string> AllowedOrigins { get; set; } = [];

        /// <summary>
        /// The TLS settings of the server. Default <c>null</c>, which serves plain <c>ws://</c>. When set, every connection is secured with
        /// TLS (<c>wss://</c>) before the HTTP request is read.
        /// </summary>
        /// <remarks>
        /// At least <see cref="SslServerAuthenticationOptions.ServerCertificate"/> (or a selection callback) is required. The TLS handshake runs within
        /// <see cref="SimpleWebSocketBaseOptions.HandshakeTimeout"/>, together with the HTTP upgrade. A client that fails it is disconnected.
        /// For mutual TLS set <see cref="SslServerAuthenticationOptions.ClientCertificateRequired"/> and a
        /// <see cref="SslServerAuthenticationOptions.RemoteCertificateValidationCallback"/>; the client certificate is then available as
        /// <see cref="WebSocketServerClient.RemoteCertificate"/> in the upgrade event.
        /// Allowed protocols default to the choice of the operating system.
        /// <code>
        /// options.Tls = new SslServerAuthenticationOptions { ServerCertificate = certificate };
        /// </code>
        /// <para>
        /// With TLS enabled, a connection over <see cref="MaxConnections"/> is closed without an answer, because a plain <c>503</c> can not be read
        /// by a TLS client and a TLS handshake would cost CPU while the server is overloaded.
        /// </para>
        /// </remarks>
        public SslServerAuthenticationOptions? Tls { get; set; }
    }
}