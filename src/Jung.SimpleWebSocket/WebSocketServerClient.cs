// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Wrappers;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace Jung.SimpleWebSocket
{
    /// <summary>
    /// Represents a WebSocket client of the server.
    /// </summary>
    public sealed class WebSocketServerClient : SimpleWebSocketBase
    {
        /// <summary>
        /// Gets the unique identifier of the WebSocket client.
        /// </summary>
        public string Id { get; private set; } = Guid.NewGuid().ToString();

        /// <summary>
        /// Gets the properties of the WebSocket client.
        /// </summary>
        /// <remarks>
        /// The properties can be used to store additional information about the client.
        /// </remarks>
        public ConcurrentDictionary<string, object> Properties { get; } = [];

        /// <summary>
        /// Gets the connection of the WebSocket client.
        /// </summary>
        internal ITcpClient? ClientConnection { get; private set; }

        /// <summary>
        /// Gets the stream of the connection when it is secured with TLS. It is released together with the connection.
        /// </summary>
        private INetworkStream? _tlsStream;

        /// <summary>
        /// Gets the certificate the client presented during the TLS handshake. <c>null</c> if the server does not use TLS or the client
        /// did not present a certificate (see <see cref="SimpleWebSocketServerOptions.Tls"/>).
        /// </summary>
        public System.Security.Cryptography.X509Certificates.X509Certificate? RemoteCertificate => (_tlsStream as TlsStreamWrapper)?.RemoteCertificate;

        /// <summary>
        /// Remembers the TLS stream of the connection, so it is disposed with the client.
        /// </summary>
        /// <param name="stream">The secured stream.</param>
        internal void UseTlsStream(INetworkStream stream)
        {
            _tlsStream = stream;
        }

        /// <summary>
        /// Gets the time (UTC) when the connection of the client was accepted.
        /// </summary>
        public DateTime ConnectedAt { get; } = DateTime.UtcNow;

        /// <summary>
        /// Gets the remote endpoint of the WebSocket client.
        /// </summary>
        public EndPoint? RemoteEndPoint => ClientConnection?.RemoteEndPoint;

        /// <summary>
        /// A flag indicating whether the sever connection is disposed.
        /// </summary>
        private int _disposed = 0;

        /// <summary>
        /// Initializes a new instance of the <see cref="WebSocketServerClient"/> class.
        /// </summary>
        /// <param name="dispatcher"></param>
        /// <param name="clientConnection">The connection of the client.</param>
        /// <param name="logger"></param>
        /// <param name="options"></param>
        internal WebSocketServerClient(IMessageDispatcher dispatcher, ITcpClient clientConnection, SimpleWebSocketBaseOptions options, ILogger<SimpleWebSocketServer>? logger)
            : base(options, dispatcher, logger)
        {
            ClientConnection = clientConnection;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="WebSocketServerClient"/> class without a client connection.
        /// </summary>
        /// <remarks>
        /// This constructor is used for unit tests
        /// </remarks>
        internal WebSocketServerClient()
            : base(new SimpleWebSocketServerOptions())
        {
        }

        /// <summary>
        /// Checks that a string can be used as a client id. Any string that is not empty or white space is valid.
        /// </summary>
        /// <param name="id">The id to check.</param>
        /// <param name="paramName">The name of the parameter that is reported in the exception.</param>
        /// <exception cref="ArgumentException">The id is <c>null</c>, empty or consists only of white space.</exception>
        internal static void ValidateId(string? id, string paramName = "id")
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id, paramName);
        }

        /// <summary>
        /// Updates the WebSocket client with a new identifier.
        /// </summary>
        /// <remarks>
        /// This only changes the id of the client. The server has to move its entry as well, so use
        /// <see cref="SimpleWebSocketServer.ChangeClientId(WebSocketServerClient, string)"/> for a client that is connected.
        /// </remarks>
        /// <param name="id">The new identifier of the client</param>
        /// <exception cref="ArgumentException">Throws when the id is empty or consists only of white space.</exception>
        internal void UpdateId(string id)
        {
            ValidateId(id);
            Id = id;
        }

        /// <summary>
        /// Sends a text message to the client.
        /// </summary>
        /// <param name="message">The text to send.</param>
        /// <param name="cancellationToken">A token to cancel the send.</param>
        /// <returns>A task that completes when the message is sent.</returns>
        /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
        /// <exception cref="Exceptions.WebSocketClientException">The message could not be sent.</exception>
        public async Task SendTextMessageAsync(string message, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var buffer = Encoding.UTF8.GetBytes(message);
            await SendDataAsync(buffer, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends binary data to the client as one message.
        /// </summary>
        /// <param name="data">The payload to send.</param>
        /// <param name="cancellationToken">A token to cancel the send.</param>
        /// <returns>A task that completes when the message is sent.</returns>
        /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
        /// <exception cref="Exceptions.WebSocketClientException">The data could not be sent.</exception>
        public async Task SendBinaryDataAsync(byte[] data, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            await SendDataAsync(data, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Sends a file to the client as one binary message. No other message is sent in between its frames.
        /// </summary>
        /// <param name="filePath">The path of the file to send.</param>
        /// <param name="cancellationToken">A token to cancel the send.</param>
        /// <returns>A task that completes when the file is sent.</returns>
        /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
        /// <exception cref="FileNotFoundException">The file does not exist.</exception>
        /// <exception cref="Exceptions.WebSocketClientException">The file could not be sent.</exception>
        public async Task SendFileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (!File.Exists(filePath)) throw new FileNotFoundException("File not found", filePath);
            await SendFileAsync(filePath, _options.SendFileBufferSize, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Releases the resources used by the current instance of the class.
        /// </summary>
        /// <param name="disposing"><see langword="true"/> to release both managed and unmanaged resources; <see langword="false"/> to release
        /// only unmanaged resources. This  is the typical pattern for the Dispose method.</param>
        private protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            if (disposing)
            {
                try
                {
                    _tlsStream?.Dispose();
                }
                catch
                {
                    // Ignore exceptions during disposal
                }

                try
                {
                    ClientConnection?.Dispose();
                    ClientConnection = null;
                }
                catch
                {
                    // Ignore exceptions during disposal
                }
            }
            // no unmanaged resources to release here

            base.Dispose(disposing);
        }

        /// <summary>
        /// Closes the connection. A peer that does not answer the close frame within <see cref="SimpleWebSocketBaseOptions.CloseTimeout"/> is aborted.
        /// </summary>
        /// <param name="closeStatus">The close status to send.</param>
        /// <param name="statusDescription">The close description to send.</param>
        /// <param name="cancellationToken">A token to cancel the close.</param>
        internal async Task CloseConnectionAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
        {
            DisconnectOrigin = DisconnectOrigin.Local;
            var webSocket = WebSocket;
            if (webSocket != null && webSocket.State == WebSocketState.Open)
            {
                await CloseWebSocketAsync(webSocket, closeStatus, statusDescription, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}