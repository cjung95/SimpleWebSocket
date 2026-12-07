// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using System.Net;
using System.Net.Security;

namespace Jung.SimpleWebSocket.Models
{
    /// <summary>
    /// Represents the configuration options for a simple WebSocket client.
    /// </summary>
    public class SimpleWebSocketClientOptions : SimpleWebSocketBaseOptions
    {
        /// <summary>
        /// The host name of the WebSocket server to connect to. If not set, <see cref="IPAddress"/> will be used.
        /// </summary>
        public string? HostName { get; set; }

        /// <summary>
        /// The IP address of the WebSocket server to connect to. If not set, <see cref="HostName"/> will be used.
        /// </summary>
        public IPAddress? IPAddress { get; set; }

        /// <summary>
        /// TCP port to connect to. Defaults to 8080.
        /// </summary>
        public int Port { get; set; } = 8080;

        /// <summary>
        /// Request path portion of the WebSocket endpoint. Defaults to "/".
        /// </summary>
        public string RequestPath { get; set; } = "/";

        /// <summary>
        /// Maximum time allowed for establishing the TCP connection. Default 10 seconds.
        /// </summary>
        /// <remarks>
        /// The WebSocket handshake that follows has its own limit, <see cref="SimpleWebSocketBaseOptions.HandshakeTimeout"/>.
        /// Use <see cref="Timeout.InfiniteTimeSpan"/> to disable the timeout. <see cref="TimeSpan.Zero"/> times out immediately. A connection attempt that exceeds it throws a
        /// <see cref="Exceptions.WebSocketConnectionException"/>.
        /// </remarks>
        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The TLS settings of the client. Default <c>null</c>, which connects with plain <c>ws://</c>. When set, the connection is secured with
        /// TLS (<c>wss://</c>) before the upgrade request is sent. <c>new SslClientAuthenticationOptions()</c> is enough to use the
        /// certificate validation of the operating system.
        /// </summary>
        /// <remarks>
        /// <see cref="SslClientAuthenticationOptions.TargetHost"/> defaults to <see cref="Host"/>. The object is not changed; the client
        /// works with a copy. Use <see cref="SslClientAuthenticationOptions.RemoteCertificateValidationCallback"/> to trust a self-signed certificate
        /// (compare its thumbprint, never accept everything) and <see cref="SslClientAuthenticationOptions.ClientCertificates"/> for mutual TLS.
        /// The TLS handshake runs within <see cref="SimpleWebSocketBaseOptions.HandshakeTimeout"/>; a failure throws a
        /// <see cref="Exceptions.WebSocketUpgradeException"/>.
        /// </remarks>
        public SslClientAuthenticationOptions? Tls { get; set; }

        /// <summary>
        /// Creates options from a <c>ws://</c> or <c>wss://</c> address.
        /// </summary>
        /// <param name="uri">The address, for example <c>wss://example.com:8443/chat?token=abc</c>.</param>
        /// <returns>Options with host, port, request path (including the query) and, for <c>wss</c>, <see cref="Tls"/> set to default options.</returns>
        /// <exception cref="ArgumentException">The scheme is not <c>ws</c> or <c>wss</c>, or the address is not absolute.</exception>
        public static SimpleWebSocketClientOptions FromUri(Uri uri)
        {
            ArgumentNullException.ThrowIfNull(uri);
            if (!uri.IsAbsoluteUri)
            {
                throw new ArgumentException("The address must be absolute.", nameof(uri));
            }

            var secure = uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase);
            if (!secure && !uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The scheme '{uri.Scheme}' is not supported. Use ws or wss.", nameof(uri));
            }

            var options = new SimpleWebSocketClientOptions
            {
                Port = uri.IsDefaultPort ? (secure ? 443 : 80) : uri.Port,
                RequestPath = uri.PathAndQuery
            };

            if (System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address))
            {
                options.IPAddress = address;
            }
            else
            {
                options.HostName = uri.Host;
            }

            if (secure)
            {
                options.Tls = new SslClientAuthenticationOptions();
            }
            return options;
        }

        /// <inheritdoc cref="FromUri(Uri)"/>
        /// <param name="uri">The address as text.</param>
        public static SimpleWebSocketClientOptions FromUri(string uri)
        {
            ArgumentNullException.ThrowIfNull(uri);
            return FromUri(new Uri(uri, UriKind.Absolute));
        }

        /// <summary>
        /// Returns the effective host as a string, preferring HostName over IPAddress.
        /// </summary>
        public string Host => HostName ?? IPAddress?.ToString() ?? throw new InvalidOperationException("Either HostName or IPAddress must be set.");
    }
}