// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Wrappers;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;

namespace Jung.SimpleWebSocket.Helpers
{
    /// <summary>
    /// Runs the TLS handshake on a connection before the HTTP upgrade.
    /// </summary>
    internal static class TlsHelper
    {
        /// <summary>
        /// Authenticates the server side of a connection.
        /// </summary>
        /// <param name="inner">The connection to secure. It is disposed together with the result.</param>
        /// <param name="options">The TLS options of the server.</param>
        /// <param name="cancellationToken">A token to cancel the handshake.</param>
        /// <returns>The secured stream.</returns>
        /// <exception cref="WebSocketUpgradeException">The TLS handshake failed.</exception>
        internal static async Task<TlsStreamWrapper> AuthenticateAsServerAsync(INetworkStream inner, SslServerAuthenticationOptions options, CancellationToken cancellationToken)
        {
            var sslStream = new SslStream(inner.Stream, leaveInnerStreamOpen: false);
            try
            {
                await sslStream.AuthenticateAsServerAsync(options, cancellationToken).ConfigureAwait(false);
                return new TlsStreamWrapper(sslStream);
            }
            catch (Exception exception) when (exception is AuthenticationException or IOException)
            {
                await sslStream.DisposeAsync().ConfigureAwait(false);
                throw new WebSocketUpgradeException("The TLS handshake failed.", exception);
            }
            catch
            {
                await sslStream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Authenticates the client side of a connection.
        /// </summary>
        /// <param name="inner">The connection to secure. It is disposed together with the result.</param>
        /// <param name="options">The TLS options of the client. <see cref="SslClientAuthenticationOptions.TargetHost"/> must be set.</param>
        /// <param name="cancellationToken">A token to cancel the handshake.</param>
        /// <returns>The secured stream.</returns>
        /// <exception cref="WebSocketUpgradeException">The TLS handshake failed, for example because the certificate of the server is not trusted.</exception>
        internal static async Task<TlsStreamWrapper> AuthenticateAsClientAsync(INetworkStream inner, SslClientAuthenticationOptions options, CancellationToken cancellationToken)
        {
            var sslStream = new SslStream(inner.Stream, leaveInnerStreamOpen: false);
            try
            {
                await sslStream.AuthenticateAsClientAsync(options, cancellationToken).ConfigureAwait(false);
                return new TlsStreamWrapper(sslStream);
            }
            catch (Exception exception) when (exception is AuthenticationException or IOException)
            {
                await sslStream.DisposeAsync().ConfigureAwait(false);
                throw new WebSocketUpgradeException("The TLS handshake failed.", exception);
            }
            catch
            {
                await sslStream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Copies the client TLS options, so the object of the user is never changed, and fills in the target host if it is empty.
        /// </summary>
        /// <param name="source">The options of the user.</param>
        /// <param name="host">The host the client connects to. It is used as <see cref="SslClientAuthenticationOptions.TargetHost"/> if none is set.</param>
        /// <returns>A copy of the options.</returns>
        internal static SslClientAuthenticationOptions CreateClientOptions(SslClientAuthenticationOptions source, string host)
        {
            var copy = new SslClientAuthenticationOptions();
            foreach (var property in typeof(SslClientAuthenticationOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.CanRead && property.SetMethod is { IsPublic: true })
                {
                    property.SetValue(copy, property.GetValue(source));
                }
            }

            if (string.IsNullOrEmpty(copy.TargetHost))
            {
                copy.TargetHost = host;
            }
            return copy;
        }
    }
}
