// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Delegates;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Flows;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.EventArguments;
using Jung.SimpleWebSocket.Models.Messages;
using Jung.SimpleWebSocket.Utility;
using Jung.SimpleWebSocket.Wrappers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.WebSockets;

namespace Jung.SimpleWebSocket
{
    /// <summary>
    /// A simple WebSocket server.
    /// </summary>
    /// <remarks>
    /// Initializes a new instance of the <see cref="SimpleWebSocketServer"/> class that listens
    /// for incoming connection attempts on the specified local IP address and port number.
    /// </remarks>
    public sealed class SimpleWebSocketServer : IWebSocketServer, IDisposable
    {
        /// <inheritdoc/>
        public IPAddress LocalIpAddress { get; }

        /// <inheritdoc/>
        /// <remarks>
        /// If port 0 was requested, this is the port chosen by the operating system once the server is started.
        /// A restarted server reuses that port.
        /// </remarks>
        public int Port { get; private set; }

        /// <summary>
        /// The logger to write internal log messages.
        /// </summary>
        private readonly ILogger<SimpleWebSocketServer>? _logger;

        /// <summary>
        /// Represents the message dispatcher used to route messages to their appropriate handlers.
        /// </summary>
        private readonly MessageDispatcher _messageDispatcher;

        /// <inheritdoc/>
        public event EventHandler<ClientConnectedArgs>? ClientConnected;
        /// <inheritdoc/>
        public event EventHandler<ClientDisconnectedArgs>? ClientDisconnected;
        /// <inheritdoc/>
        public event EventHandler<ClientMessageReceivedArgs>? MessageReceived;
        /// <inheritdoc/>
        public event EventHandler<ClientBinaryMessageReceivedArgs>? BinaryMessageReceived;
        /// <inheritdoc/>
        public event EventHandler<ClientBinaryMessageSavedArgs>? BinaryMessageSaved;
        /// <inheritdoc/>
        public event AsyncEventHandler<ClientUpgradeRequestReceivedArgs>? ClientUpgradeRequestReceivedAsync;

        /// <summary>
        /// The CancellationTokenSource for managing cancellation.
        /// </summary>
        private CancellationTokenSource _cancellationTokenSource = new();

        /// <summary>
        /// A dictionary of active clients.
        /// </summary>
        internal ConcurrentDictionary<string, WebSocketServerClient> ActiveClients { get; } = [];

        /// <inheritdoc />
        public string[] ClientIds => [.. ActiveClients.Keys];

        /// <inheritdoc />
        public int ClientCount => ActiveClients.Count;

        /// <inheritdoc/>
        public bool IsListening => _tcpListener?.IsListening ?? false;

        /// <summary>
        /// The options for the server.
        /// </summary>
        private readonly SimpleWebSocketServerOptions _options;

        /// <summary>
        /// A flag indicating whether the server is started.
        /// </summary>
        public bool IsStarted => _isStarted == 1;

        /// <summary>
        /// A flag indicating whether the server is started.
        /// <para>0 = false, 1 = true</para>
        /// </summary>
        private int _isStarted;

        /// <summary>
        /// A flag indicating whether the server is shutting down.
        /// <para>0 = false, 1 = true</para>
        /// </summary>
        private int _serverShuttingDown;

        /// <summary>
        /// The number of connections that are currently handled, from accept until the connection is released.
        /// </summary>
        private int _connectionCount;

        /// <summary>
        /// Guards every change that touches more than one entry of <see cref="ActiveClients"/> (add, remove, change of an id).
        /// </summary>
        private readonly object _clientsLock = new();

        /// <summary>
        /// A flag indicating whether the server is disposed.
        /// </summary>
        public bool Disposed => _disposed == 1;

        /// <summary>
        /// A flag indicating whether the server is disposed.
        /// <para>0 = false, 1 = true</para>
        /// </summary>
        private int _disposed;

        /// <summary>
        /// A flag indicating whether the server is disposing.
        /// <para>0 = false, 1 = true</para>
        /// </summary>
        private int _disposing;

        /// <summary>
        /// The server that listens for incoming connection attempts.
        /// </summary>
        private ITcpListener? _tcpListener;

        /// <summary>
        /// Represents an internal utility for raising asynchronous events.
        /// </summary>
        private readonly AsyncEventRaiser _asyncEventRaiser;

        /// <param name="options">The options for the server</param>
        /// <param name="logger">A logger to write internal log messages</param>
        public SimpleWebSocketServer(SimpleWebSocketServerOptions options, ILogger<SimpleWebSocketServer>? logger = null)
        {
            LocalIpAddress = options.LocalIpAddress;
            Port = options.Port;
            _options = options;
            _logger = logger;

            _messageDispatcher = new MessageDispatcher();
            _asyncEventRaiser = new AsyncEventRaiser(logger);
            RegisterDispatcherHandlers();
        }

        /// <summary>
        /// Registers handlers for various message types with the message dispatcher.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        private void RegisterDispatcherHandlers()
        {

            // The handlers only queue the event on the queue of the sending client (the dispatcher is shared by all clients).
            // The queue raises it later, in order.
            _messageDispatcher.RegisterHandler<TextReceivedMessage>((client, message, token) =>
            {
                var args = new ClientMessageReceivedArgs(message.ReceivedMessage, GetClientId(client));
                return client.EnqueueEventAsync(() => _asyncEventRaiser.Raise(MessageReceived, this, args), token);
            });

            _messageDispatcher.RegisterHandler<BinaryReceivedMessage>((client, message, token) =>
            {
                var args = new ClientBinaryMessageReceivedArgs(message.ReceivedData, GetClientId(client));
                return client.EnqueueEventAsync(() => _asyncEventRaiser.Raise(BinaryMessageReceived, this, args), token);
            });

            _messageDispatcher.RegisterHandler<ConnectionClosedMessage>((client, message, token) =>
            {
                var args = new ClientDisconnectedArgs(message.CloseStatusDescription, (WebSocketServerClient)client);
                return client.EnqueueEventAsync(() => _asyncEventRaiser.Raise(ClientDisconnected, this, args), token);
            });

            _messageDispatcher.RegisterHandler<BinaryMessageSavedMessage>((client, message, token) =>
            {
                var args = new ClientBinaryMessageSavedArgs(message.FileStream, message.Length, message.TempFilePath, message.Cleanup, GetClientId(client));
                return client.EnqueueEventAsync(
                    () => _asyncEventRaiser.RaiseOrDiscard(BinaryMessageSaved, this, args, message.Discard),
                    token,
                    onDropped: () => _asyncEventRaiser.Discard(message.Discard));
            });

            static string GetClientId(SimpleWebSocketBase client)
            {
                return client is WebSocketServerClient serverClient ? serverClient.Id : throw new InvalidOperationException("Client is not a WebSocketServerClient");
            }

        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SimpleWebSocketServer"/> class that listens
        /// for incoming connection attempts on the specified local IP address and port number.
        /// </summary>
        /// <param name="options">The options for the server</param>
        /// <param name="logger">A logger to write internal log messages</param>
        public SimpleWebSocketServer(IOptions<SimpleWebSocketServerOptions> options, ILogger<SimpleWebSocketServer>? logger = null)
            : this(options.Value, logger)
        {
        }

        /// <summary>
        /// Constructor for dependency injection (used in tests)
        /// </summary>
        /// <param name="options">The options for the server</param>
        /// <param name="tcpListener">A wrapped tcp listener</param>
        /// <param name="logger">>A logger to write internal log messages</param>
        internal SimpleWebSocketServer(SimpleWebSocketServerOptions options, ITcpListener tcpListener, ILogger<SimpleWebSocketServer>? logger = null)
            : this(options, logger)
        {
            _tcpListener = tcpListener;
        }

        /// <inheritdoc/>
        public void Start(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (Interlocked.Exchange(ref _isStarted, 1) == 1)
            {
                throw new WebSocketServerException("Server is already started");
            }

            CancellationTokenSource? linkedTokenSource = null;
            ITcpListener listener;
            try
            {
                _cancellationTokenSource = new CancellationTokenSource();
                linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);

                listener = _tcpListener ??= new TcpListenerWrapper(LocalIpAddress, Port);
                listener.Start();
                if (listener.LocalPort != 0)
                {
                    // read back the bound port, which is relevant if port 0 was requested
                    Port = listener.LocalPort;
                }
            }
            catch
            {
                // A server that failed to start (for example because the port is in use) must be startable again.
                linkedTokenSource?.Dispose();
                _tcpListener?.Dispose();
                _tcpListener = null;
                Interlocked.Exchange(ref _isStarted, 0);
                throw;
            }

            _ = Task.Run(() => AcceptClientsAsync(listener, linkedTokenSource));
        }

        /// <summary>
        /// The first delay after a failed accept. It doubles with every further failure in a row.
        /// </summary>
        internal static readonly TimeSpan AcceptErrorBaseDelay = TimeSpan.FromMilliseconds(100);

        /// <summary>
        /// The longest delay after a failed accept.
        /// </summary>
        internal static readonly TimeSpan AcceptErrorMaxDelay = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Accepts connections until the server is stopped.
        /// </summary>
        /// <param name="listener">The listener to accept connections from. It is a parameter, because the field is cleared on shutdown.</param>
        /// <param name="linkedTokenSource">The source of the token that stops the loop. It is disposed when the loop ends.</param>
        private async Task AcceptClientsAsync(ITcpListener listener, CancellationTokenSource linkedTokenSource)
        {
            using (linkedTokenSource)
            {
                var token = linkedTokenSource.Token;
                var consecutiveErrors = 0;
                _logger?.LogInformation("Server started at {LocalIpAddress}:{Port}", LocalIpAddress, Port);

                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        // Accept the client
                        var tcpClient = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                        consecutiveErrors = 0;
                        StartHandlingConnection(tcpClient, token);
                    }
                    catch (Exception) when (token.IsCancellationRequested)
                    {
                        // Ignore the exception, because it is thrown when cancellation is requested
                        // (or because the listener was disposed while the server shuts down)
                    }
                    catch (Exception exception)
                    {
                        consecutiveErrors++;
                        var delay = GetAcceptErrorDelay(consecutiveErrors);
                        _logger?.LogError(exception, "Error while accepting Client. Waiting {delay} before the next attempt.", delay);

                        // Without the delay a permanent error (for example running out of handles) would make this loop spin.
                        try
                        {
                            await Task.Delay(delay, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // The server is stopping
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Gets the time to wait after a number of failed accepts in a row.
        /// </summary>
        /// <param name="consecutiveErrors">The number of failures in a row, at least 1.</param>
        internal static TimeSpan GetAcceptErrorDelay(int consecutiveErrors)
        {
            var exponent = Math.Min(consecutiveErrors - 1, 16);
            var delay = TimeSpan.FromTicks(AcceptErrorBaseDelay.Ticks << exponent);
            return delay < AcceptErrorMaxDelay ? delay : AcceptErrorMaxDelay;
        }

        /// <summary>
        /// Counts the connection and hands it to <see cref="HandleClientAsync"/>, or rejects it if the connection limit is reached.
        /// </summary>
        /// <param name="tcpClient">The accepted connection.</param>
        /// <param name="cancellationToken">The cancellation token of the server.</param>
        private void StartHandlingConnection(ITcpClient tcpClient, CancellationToken cancellationToken)
        {
            // Count first, then compare. Two connections that arrive at the same time can never both slip under the limit.
            var connections = Interlocked.Increment(ref _connectionCount);
            var maxConnections = _options.MaxConnections;
            if (maxConnections > 0 && connections > maxConnections)
            {
                Interlocked.Decrement(ref _connectionCount);
                _logger?.LogDebug("Connection from {endpoint} rejected, the limit of {maxConnections} connections is reached", tcpClient.RemoteEndPoint, maxConnections);
                if (_options.Tls != null)
                {
                    // A plain 503 can not be read by a TLS client, and a handshake costs CPU while overloaded. Just close.
                    tcpClient.Dispose();
                }
                else
                {
                    _ = ClientHandlingFlow.RejectConnectionLimitAsync(tcpClient, _logger, cancellationToken);
                }
                return;
            }

            var client = new WebSocketServerClient(_messageDispatcher, tcpClient, _options, _logger);
            _logger?.LogDebug("Client connected from {endpoint}", tcpClient.RemoteEndPoint);

            _ = HandleClientAsync(client, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task ShutdownServerAsync(WebSocketCloseStatus closeStatus = WebSocketCloseStatus.EndpointUnavailable, string closeDescription = "Server is shutting down", CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();

            if (Interlocked.Exchange(ref _serverShuttingDown, 1) == 1)
            {
                _logger?.LogInformation("Server is already shutting down");
                return;
            }

            try
            {
                if (Interlocked.Exchange(ref _isStarted, 0) == 0)
                {
                    _logger?.LogInformation("Server is not started");
                    return;
                }

                _logger?.LogInformation("Shutting down server...");

                using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);

                // copying the active clients to avoid a collection modified exception.
                // A client that does not answer the close frame must not block the shutdown: it is aborted after CloseTimeout.
                var activeClients = ActiveClients.Values.ToArray();
                await Task.WhenAll(activeClients.Select(client => CloseAndDisposeClientAsync(client, closeStatus, closeDescription, linkedTokenSource.Token))).ConfigureAwait(false);

                CleanupServerResources();
                _logger?.LogInformation("Server shutdown complete.");
            }
            finally
            {
                // Also reset when the server was not started, otherwise the next shutdown would be skipped.
                Interlocked.Exchange(ref _serverShuttingDown, 0);
            }
        }

        /// <summary>
        /// Closes a client, then removes and disposes it, even if the close fails or times out.
        /// </summary>
        private async Task CloseAndDisposeClientAsync(WebSocketServerClient client, WebSocketCloseStatus closeStatus, string closeDescription, CancellationToken cancellationToken)
        {
            try
            {
                await client.CloseConnectionAsync(closeStatus, closeDescription, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // It is not the server's problem if a client does not close the connection
                _logger?.LogDebug(exception, "Client {clientId} did not close cleanly during the shutdown.", client.Id);
            }
            finally
            {
                RemoveClient(client);
                client.Dispose();
            }
        }

        /// <inheritdoc/>
        /// <exception cref="ClientNotFoundException">No client with the id is connected.</exception>
        public WebSocketServerClient GetClientById(string clientId)
        {
            ThrowIfDisposed();

            if (TryGetClientById(clientId, out var client))
            {
                return client;
            }
            throw new ClientNotFoundException(message: "Client not found");
        }

        /// <inheritdoc/>
        public bool TryGetClientById(string clientId, [NotNullWhen(true)] out WebSocketServerClient? client)
        {
            ThrowIfDisposed();

            if (ActiveClients.TryGetValue(clientId, out client))
            {
                if (client != null)
                {
                    return true;
                }
            }
            return false;
        }

        /// <inheritdoc/>
        public void ChangeClientId(WebSocketServerClient client, string newId)
        {
            ThrowIfDisposed();
            ArgumentNullException.ThrowIfNull(client);

            // Validate everything before the dictionary is touched, so a failure can not lose the client.
            WebSocketServerClient.ValidateId(newId, nameof(newId));

            lock (_clientsLock)
            {
                var oldId = client.Id;
                if (!ActiveClients.TryGetValue(oldId, out var registered) || !ReferenceEquals(registered, client))
                {
                    throw new ClientNotFoundException(message: "A client with the given clientId was not found");
                }

                if (string.Equals(oldId, newId, StringComparison.Ordinal))
                {
                    return;
                }

                // Because the id is the key of the dictionary, the client is registered under the new id first. TryAdd claims the id
                // atomically and fails without changing anything if it is taken. Only then the old entry is removed,
                // so at no point the client is missing from the dictionary.
                if (!ActiveClients.TryAdd(newId, client))
                {
                    throw new ClientIdAlreadyExistsException(message: "A client with the new clientId already exists");
                }

                try
                {
                    client.UpdateId(newId);
                }
                catch
                {
                    // restore the old state
                    ActiveClients.TryRemove(new KeyValuePair<string, WebSocketServerClient>(newId, client));
                    throw;
                }

                ActiveClients.TryRemove(new KeyValuePair<string, WebSocketServerClient>(oldId, client));
            }
        }

        /// <summary>
        /// Adds a client under its current id.
        /// </summary>
        /// <param name="client">The client to add.</param>
        /// <returns><c>true</c> if the client was added. <c>false</c> if another client already uses the id.</returns>
        internal bool TryAddClient(WebSocketServerClient client)
        {
            lock (_clientsLock)
            {
                return ActiveClients.TryAdd(client.Id, client);
            }
        }

        /// <summary>
        /// Removes a client. The entry is only removed if it belongs to this very client, never a different client with the same id.
        /// </summary>
        /// <param name="client">The client to remove.</param>
        /// <returns><c>true</c> if the client was registered and is removed now.</returns>
        internal bool RemoveClient(WebSocketServerClient client)
        {
            lock (_clientsLock)
            {
                return ActiveClients.TryRemove(new KeyValuePair<string, WebSocketServerClient>(client.Id, client));
            }
        }

        /// <inheritdoc/>
        public async Task CloseClientConnectionAsync(WebSocketServerClient client, WebSocketCloseStatus closeStatus = WebSocketCloseStatus.NormalClosure, string closeDescription = "Connection closed by server", CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (RemoveClient(client))
            {
                using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);
                await client.CloseConnectionAsync(closeStatus, closeDescription, linkedTokenSource.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Handles the client connection.
        /// </summary>
        /// <param name="client">The client to handle</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>A asynchronous task</returns>
        private async Task HandleClientAsync(WebSocketServerClient client, CancellationToken cancellationToken)
        {
            var flow = new ClientHandlingFlow(this, client, _options, _logger, cancellationToken);
            try
            {
                // Load the request context 
                await flow.LoadRequestContext().ConfigureAwait(false);

                // Raise async client upgrade request received event
                var eventArgs = await flow.RaiseUpgradeEventAsync(ClientUpgradeRequestReceivedAsync).ConfigureAwait(false);

                // Respond to the upgrade request
                if (eventArgs.AcceptRequest)
                {
                    // The id is applied and reserved before the upgrade response is sent. Afterwards a duplicate could only be
                    // handled by dropping the connection, but now it can still be answered with an HTTP error.
                    if (flow.TryReserveClientId(eventArgs.ClientId))
                    {
                        // Accept the WebSocket connection
                        await flow.AcceptWebSocketAsync(eventArgs.SubProtocol).ConfigureAwait(false);

                        _logger?.LogDebug("Connection upgraded, now listening on Client {clientId}", flow.Client.Id);
                        // Queued before the receive loop starts, so it is raised before the first message of this client.
                        var connectedArgs = new ClientConnectedArgs(flow.Client.Id);
                        await client.EnqueueEventAsync(() => _asyncEventRaiser.Raise(ClientConnected, this, connectedArgs), cancellationToken).ConfigureAwait(false);

                        // Start listening for messages
                        await client.ProcessWebSocketMessagesAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        _logger?.LogDebug("Client id {clientId} is already in use, the upgrade request is answered with 409", client.Id);
                        await flow.RejectDuplicateClientIdAsync().ConfigureAwait(false);
                    }
                }
                else
                {
                    // Reject the WebSocket connection
                    _logger?.LogDebug("Client upgrade request rejected by ClientUpgradeRequestReceivedAsync event.");
                    await flow.RejectWebSocketAsync(eventArgs.ResponseContext).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Ignore the exception, because it is thrown when cancellation is requested
            }
            catch (WebSocketUpgradeException exception)
            {
                _logger?.LogWarning(exception, "The upgrade of Client {clientId} failed", flow.Client.Id);
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "Error while handling the Client {clientId}", flow.Client.Id);
            }
            finally
            {
                // The connection is always released, whoever ended it. Only the disconnected event depends on
                // DisconnectOrigin, and that is raised by the receive loop.
                try
                {
                    flow.RemoveAndDisposeClient();
                }
                finally
                {
                    Interlocked.Decrement(ref _connectionCount);
                }
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (Volatile.Read(ref _disposing) == 0)
            {
                try
                {
                    // Dispose finds the server already shut down and only releases what is left.
                    await ShutdownServerAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger?.LogDebug(exception, "The server did not shut down cleanly while disposing.");
                }
            }

            Dispose();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposing, 1) == 1)
            {
                return;
            }

            try
            {
                // Unsubscribe all event handlers
                ClientConnected = null;
                ClientDisconnected = null;
                MessageReceived = null;
                BinaryMessageReceived = null;
                BinaryMessageSaved = null;
                ClientUpgradeRequestReceivedAsync = null;

                // Shutdown server and free resources
                try
                {
                    ShutdownServerAsync().GetAwaiter().GetResult();
                }
                catch
                {
                    // Ignore exceptions during shutdown
                    CleanupServerResources();
                }

                GC.SuppressFinalize(this);
            }
            finally
            {
                Interlocked.Exchange(ref _disposed, 1);
            }
        }

        private void CleanupServerResources()
        {
            _cancellationTokenSource?.Cancel();
            _tcpListener?.Dispose();
            _tcpListener = null;
            ActiveClients.Clear();
        }

        private void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
        }
    }
}