// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Delegates;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Helpers;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.EventArguments;
using Jung.SimpleWebSocket.Models.Messages;
using Jung.SimpleWebSocket.Utility;
using Jung.SimpleWebSocket.Wrappers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;

namespace Jung.SimpleWebSocket
{
    /// <summary>
    /// A simple WebSocket client.
    /// </summary>
    /// <remarks>
    /// Initializes a new instance of the <see cref="SimpleWebSocketClient"/> class that connects to a WebSocket server.
    /// </remarks>
    public sealed class SimpleWebSocketClient : SimpleWebSocketBase, IWebSocketClient
    {
        /// <inheritdoc/>
        public string Host { get; }
        /// <inheritdoc/>
        public int Port { get; }
        /// <inheritdoc/>
        public string RequestPath { get; }

        /// <inheritdoc/>
        public bool IsConnected => WebSocket?.State == WebSocketState.Open;

        /// <inheritdoc/>
        public event EventHandler<DisconnectedArgs>? Disconnected;
        /// <inheritdoc/>
        public event EventHandler<MessageReceivedArgs>? MessageReceived;
        /// <inheritdoc/>
        public event EventHandler<BinaryMessageReceivedArgs>? BinaryMessageReceived;
        /// <inheritdoc/>
        public event EventHandler<BinaryMessageSavedArgs>? BinaryMessageSaved;

        /// <inheritdoc/>
        public event AsyncEventHandler<SendingUpgradeRequestArgs>? SendingUpgradeRequestAsync;

        /// <summary>
        /// The client options.
        /// </summary>
        private readonly SimpleWebSocketClientOptions _clientOptions;

        /// <summary>
        /// The state of the latest connection. Every connection has its own state, so a finished connection never touches a newer one.
        /// </summary>
        private volatile ClientConnection? _connection;

        /// <summary>
        /// A value indicating whether <see cref="ConnectAsync"/> is running.
        /// <para>0=Not connecting, 1=Connecting</para>
        /// </summary>
        private int _connectInProgress = 0;

        /// <summary>
        /// A value indicating whether the client is disconnecting.
        /// <para>0=Not disconnecting, 1=Disconnecting</para>
        /// </summary>
        private int _clientIsDisconnecting = 0;

        /// <summary>
        /// A flag indicating whether the sever connection is disposed.
        /// <para>0=Not Disposed, 1=Disposed</para>
        /// </summary>
        private int _disposed = 0;

        /// <summary>
        /// Represents an internal utility for raising asynchronous events.
        /// </summary>
        private readonly AsyncEventRaiser _asyncEventRaiser;

        /// <summary>
        /// Initializes a new instance of the <see cref="SimpleWebSocketClient"/> class with the specified options and an optional logger.
        /// </summary>
        /// <param name="options">The configuration options for the WebSocket client</param>
        /// <param name="logger">A logger to write internal log messages</param>
        public SimpleWebSocketClient(SimpleWebSocketClientOptions options, ILogger<SimpleWebSocketClient>? logger = null)
            : base(options, logger)
        {
            _clientOptions = options;
            Host = options.Host;
            Port = options.Port;
            RequestPath = options.RequestPath;

            _asyncEventRaiser = new AsyncEventRaiser(logger);

            InitializeMessageDispatcher();
        }

        /// <summary>
        /// registers message handlers to the dispatcher
        /// </summary>
        private void InitializeMessageDispatcher()
        {
            // The handlers only queue the event. The queue of the connection raises it later, in order.
            _messageDispatcher.RegisterHandler<BinaryMessageSavedMessage>((sender, message, token) =>
            {
                var args = new BinaryMessageSavedArgs(message.FileStream, message.Length, message.TempFilePath, message.Cleanup);
                return sender.EnqueueEventAsync(
                    () => _asyncEventRaiser.RaiseOrDiscard(BinaryMessageSaved, this, args, message.Discard),
                    token,
                    onDropped: () => _asyncEventRaiser.Discard(message.Discard));
            });

            _messageDispatcher.RegisterHandler<BinaryReceivedMessage>((sender, message, token) =>
            {
                var args = new BinaryMessageReceivedArgs(message.ReceivedData);
                return sender.EnqueueEventAsync(() => _asyncEventRaiser.Raise(BinaryMessageReceived, this, args), token);
            });

            _messageDispatcher.RegisterHandler<ConnectionClosedMessage>((sender, message, token) =>
            {
                var args = new DisconnectedArgs(message.CloseStatusDescription ?? string.Empty);
                return sender.EnqueueEventAsync(() => _asyncEventRaiser.Raise(Disconnected, this, args), token);
            });

            _messageDispatcher.RegisterHandler<TextReceivedMessage>((sender, message, token) =>
            {
                var args = new MessageReceivedArgs(message.ReceivedMessage);
                return sender.EnqueueEventAsync(() => _asyncEventRaiser.Raise(MessageReceived, this, args), token);
            });
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SimpleWebSocketClient"/> class with the specified options and
        /// an optional logger.
        /// </summary>
        /// <param name="options">The configuration options for the WebSocket client. Cannot be null.</param>
        /// <param name="logger">An optional logger for capturing log messages. If null, logging is disabled.</param>
        public SimpleWebSocketClient(IOptions<SimpleWebSocketClientOptions> options, ILogger<SimpleWebSocketClient>? logger = null)
            : this(options.Value, logger)
        {
        }

        /// <inheritdoc/>
        public async Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (Interlocked.Exchange(ref _connectInProgress, 1) == 1)
            {
                throw new WebSocketClientException(message: "Client is already connecting");
            }

            try
            {
                if (IsConnected) throw new WebSocketClientException(message: "Client is already connected");

                // The previous connection may still be winding down (for example while its Disconnected event is queued). Let it finish first,
                // so it can not mix up with the new connection.
                await EndPreviousConnectionAsync(cancellationToken).ConfigureAwait(false);

                // Reset the disconnect origin
                DisconnectOrigin = DisconnectOrigin.Unknown;

                var connection = new ClientConnection(new TcpClientWrapper(), new CancellationTokenSource());
                _cancellationTokenSource = connection.CancellationTokenSource;
                _connection = connection;
                using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.CancellationTokenSource.Token);

                _logger?.LogInformation("Connecting to Server");
                try
                {
                    await ConnectTcpAsync(connection.Client, linkedTokenSource.Token).ConfigureAwait(false);
                    await WebSocketUpgradeHandler.RunWithHandshakeTimeoutAsync(_options.HandshakeTimeout, linkedTokenSource.Token,
                        token => HandleWebSocketInitiation(connection, token)).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger?.LogError(exception, "Error connecting to Server");
                    connection.CancelAndDispose();

                    if (exception is SocketException)
                    {
                        throw new WebSocketConnectionException(message: "Error connecting to Server", innerException: exception);
                    }
                    else if (exception is WebSocketException || exception is WebSocketUpgradeException || exception is WebSocketConnectionException)
                    {
                        throw;
                    }
                    else
                    {
                        throw new WebSocketClientException(message: "Error connecting to Server", innerException: exception);
                    }
                }

                _logger?.LogDebug("Connection upgraded, now listening.");
                connection.ReceiveTask = RunAndMonitorListenerBackgroundTask(connection);
            }
            finally
            {
                Interlocked.Exchange(ref _connectInProgress, 0);
            }
        }

        /// <summary>
        /// Waits until the receive task of the previous connection has finished. A connection that is not open anymore is canceled first, so a
        /// stuck handler or close can not block the new connection.
        /// </summary>
        /// <param name="cancellationToken">A token to stop waiting.</param>
        private async Task EndPreviousConnectionAsync(CancellationToken cancellationToken)
        {
            var previous = _connection;
            if (previous == null)
            {
                return;
            }

            previous.CancelAndDispose();
            // The receive task catches all exceptions, so waiting for it can not fail.
            await previous.ReceiveTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Opens the TCP connection within <see cref="SimpleWebSocketClientOptions.ConnectTimeout"/>.
        /// </summary>
        /// <param name="client">The client to connect.</param>
        /// <param name="cancellationToken">The cancellation token of the connection attempt.</param>
        /// <exception cref="WebSocketConnectionException">The timeout elapsed.</exception>
        private async Task ConnectTcpAsync(TcpClientWrapper client, CancellationToken cancellationToken)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_clientOptions.ConnectTimeout == TimeSpan.Zero)
            {
                // CancelAfter is timer based, even for zero. A connect that fails fast (a refused loopback connection) could win against
                // the timer and report a socket error instead of the timeout. Cancel at once, so that a zero timeout always times out.
                timeoutSource.Cancel();
            }
            else
            {
                timeoutSource.CancelAfter(_clientOptions.ConnectTimeout);
            }

            try
            {
                timeoutSource.Token.ThrowIfCancellationRequested();
                await client.ConnectAsync(Host, Port, timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && timeoutSource.IsCancellationRequested)
            {
                throw new WebSocketConnectionException($"Connecting to the server timed out after {_clientOptions.ConnectTimeout}.", exception);
            }
        }

        /// <summary>
        /// Executes the WebSocket message processing task of a connection and monitors for errors during execution.
        /// </summary>
        /// <remarks>This method runs the WebSocket message processing asynchronously and logs any
        /// exceptions that occur during execution. When it ends, only the resources of the given connection are released, because a newer
        /// connection may already exist.</remarks>
        /// <param name="connection">The connection this task belongs to.</param>
        /// <returns>A task representing the asynchronous operation. It never faults.</returns>
        private async Task RunAndMonitorListenerBackgroundTask(ClientConnection connection)
        {
            try
            {
                // We are using the internal cancellation token instead of the linked token
                // because the passed cancellation token in the ConnectAsync method is intended for the connection process 
                // and not for this background task.
                await ProcessWebSocketMessagesAsync(connection.CancellationTokenSource.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "An error occurred while listening to WebSocket messages.");
            }
            finally
            {
                connection.CancelAndDispose();
            }
        }

        /// <inheritdoc/>
        public async Task DisconnectAsync(string closingStatusDescription = "Closing", CancellationToken cancellationToken = default)
        {
            // Make sure we only disconnect once at a time
            if (Interlocked.Exchange(ref _clientIsDisconnecting, 1) == 1)
            {
                return;
            }

            try
            {
                var webSocket = WebSocket;
                if (webSocket != null && (webSocket.State == WebSocketState.Open || webSocket.State == WebSocketState.CloseReceived))
                {
                    using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);
                    try
                    {
                        _logger?.LogInformation("Disconnecting from Server");
                        DisconnectOrigin = DisconnectOrigin.Local;
                        // A server that does not answer the close frame within CloseTimeout is aborted. The receive loop then ends and releases the connection.
                        await CloseWebSocketAsync(webSocket, WebSocketCloseStatus.NormalClosure, closingStatusDescription, linkedTokenSource.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger?.LogError(exception, "Error closing WebSocket");

                        // The close did not happen. If the connection ends anyway, the disconnected event must not be suppressed.
                        if (DisconnectOrigin == DisconnectOrigin.Local)
                        {
                            DisconnectOrigin = DisconnectOrigin.Unknown;
                        }

                        if (exception is WebSocketException)
                        {
                            throw;
                        }
                        else
                        {
                            throw new WebSocketClientException(message: "Error closing WebSocket", innerException: exception);
                        }
                    }
                }
            }
            finally
            {
                // Always allow a later disconnect, also after a failed one.
                Interlocked.Exchange(ref _clientIsDisconnecting, 0);
            }
        }

        /// <summary>
        /// Handles the WebSocket initiation.
        /// </summary>
        /// <param name="connection">The connection to upgrade</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        private async Task HandleWebSocketInitiation(ClientConnection connection, CancellationToken cancellationToken)
        {
            // Upgrade the connection to a WebSocket
            INetworkStream stream = connection.Client.GetStream();
            connection.Stream = stream;
            if (_clientOptions.Tls != null)
            {
                var tlsOptions = TlsHelper.CreateClientOptions(_clientOptions.Tls, Host);
                stream = await TlsHelper.AuthenticateAsClientAsync(stream, tlsOptions, cancellationToken).ConfigureAwait(false);
                // Disposing the TLS stream also closes the network stream below it.
                connection.Stream = stream;
            }
            var socketWrapper = new WebSocketUpgradeHandler(stream);

            var requestContext = WebContext.CreateRequest(Host, Port, RequestPath);
            requestContext = await RaiseUpgradeEventAsync(requestContext, cancellationToken).ConfigureAwait(false);
            await socketWrapper.SendUpgradeRequestAsync(requestContext, cancellationToken).ConfigureAwait(false);
            var response = await socketWrapper.AwaitResponseAsync(_options.MaxHandshakeHeaderBytes, cancellationToken).ConfigureAwait(false);
            WebSocketUpgradeHandler.ValidateUpgradeResponse(response, requestContext);

            var webSocket = socketWrapper.CreateWebSocket(isServer: false, _options);
            connection.WebSocket = webSocket;
            UseWebSocket(webSocket);
        }

        /// <summary>
        /// Raises the upgrade event.
        /// </summary>
        /// <param name="requestContext">The request context to use for the upgrade event</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The event arguments of the upgrade request.</returns>
        internal async Task<WebContext> RaiseUpgradeEventAsync(WebContext requestContext, CancellationToken cancellationToken)
        {
            var eventArgs = new SendingUpgradeRequestArgs(requestContext, _logger);
            await _asyncEventRaiser.RaiseAsync(SendingUpgradeRequestAsync, this, eventArgs, cancellationToken).ConfigureAwait(false);
            return requestContext;
        }

        /// <inheritdoc/>
        public async Task SendTextMessageAsync(string message, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            EnsureConnected();

            var buffer = Encoding.UTF8.GetBytes(message);
            await SendDataAsync(buffer, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task SendBinaryDataAsync(byte[] data, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            EnsureConnected();

            await SendDataAsync(data, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task SendFileAsync(string filePath, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            EnsureConnected();

            if (!File.Exists(filePath)) throw new FileNotFoundException("File not found", filePath);

            await SendFileAsync(filePath, _options.SendFileBufferSize, cancellationToken).ConfigureAwait(false);
        }

        private void EnsureConnected()
        {
            if (!IsConnected) throw new WebSocketClientException(message: "Client is not connected");
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A failing or timed out close is logged and does not prevent the disposal.
        /// </remarks>
        public async ValueTask DisposeAsync()
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    await DisconnectAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger?.LogDebug(exception, "The connection did not close cleanly while disposing the client.");
                }
            }

            Dispose();
            GC.SuppressFinalize(this);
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
                    // Unsubscribe all event handlers
                    Disconnected = null;
                    MessageReceived = null;
                    BinaryMessageReceived = null;
                    BinaryMessageSaved = null;
                    SendingUpgradeRequestAsync = null;

                    CancelAndDisposeResources();
                }
                catch
                {
                    // Ignore exceptions during disposal
                }
            }
            // no unmanaged resources to release here

            base.Dispose(disposing);
        }

        private void CancelAndDisposeResources()
        {
            _cancellationTokenSource?.Cancel();
            _connection?.CancelAndDispose();
        }

        /// <summary>
        /// The resources of one connection. The receive task of the connection holds its own instance, so a connection can only release its own resources.
        /// </summary>
        private sealed class ClientConnection(TcpClientWrapper client, CancellationTokenSource cancellationTokenSource)
        {
            /// <summary>
            /// The TCP client of this connection.
            /// </summary>
            public TcpClientWrapper Client { get; } = client;

            /// <summary>
            /// Cancels the work of this connection. It is not disposed on purpose: sends may still read its token, and it holds no timer or registration.
            /// </summary>
            public CancellationTokenSource CancellationTokenSource { get; } = cancellationTokenSource;

            /// <summary>
            /// The stream of this connection, once it was created.
            /// </summary>
            public volatile INetworkStream? Stream;

            /// <summary>
            /// The WebSocket of this connection, once the handshake is done.
            /// </summary>
            public volatile IWebSocket? WebSocket;

            /// <summary>
            /// The task that receives the messages of this connection. It never faults.
            /// </summary>
            public volatile Task ReceiveTask = Task.CompletedTask;

            /// <summary>
            /// Cancels this connection and releases its resources. Can be called repeatedly.
            /// </summary>
            public void CancelAndDispose()
            {
                try
                {
                    CancellationTokenSource.Cancel();
                }
                catch
                {
                    // A callback of the token threw. The resources must be released anyway.
                }

                // The receive task calls this in its finally block and must never fault, so every step is guarded.
                TryDispose(WebSocket);
                TryDispose(Stream);
                TryDispose(Client);
            }

            private static void TryDispose(IDisposable? disposable)
            {
                try
                {
                    disposable?.Dispose();
                }
                catch
                {
                    // Nothing more can be done for a resource that fails to close.
                }
            }
        }
    }
}
