// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.MessageProcessors;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.Messages;
using Jung.SimpleWebSocket.Utility;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Text;

namespace Jung.SimpleWebSocket
{
    /// <summary>
    /// Provides a base class for implementing WebSocket communication, including message processing, binary and text
    /// message handling, and resource management.
    /// </summary>
    public abstract class SimpleWebSocketBase : IDisposable
    {
        /// <summary>
        /// The CancellationTokenSource for managing cancellation.
        /// </summary>
        private protected CancellationTokenSource _cancellationTokenSource = new();

        /// <summary>
        /// The options for the WebSocket Base.
        /// </summary>
        private protected readonly SimpleWebSocketBaseOptions _options;

        /// <summary>
        /// Provides access to the message dispatcher used for sending and processing messages within the system.
        /// </summary>
        private protected readonly IMessageDispatcher _messageDispatcher;

        /// <summary>
        /// Gets or sets the WebSocket of the client.
        /// </summary>
        private protected IWebSocket? WebSocket { get; private set; }

        /// <summary>
        /// A flag indicating whether the base is disposed.
        /// <para>0 = false, 1 = true</para>
        /// </summary>
        private protected int _baseDisposed;

        /// <summary>
        /// Represents a factory responsible for creating instances of binary message processors.
        /// </summary>
        private readonly BinaryMessageProcessorFactory _binaryMessageProcessorFactory;

        /// <summary>
        /// The logger to write internal log messages.
        /// </summary>
        private protected readonly ILogger? _logger;

        /// <summary>
        /// Serializes sends, so the frames of a multi-frame message are never interleaved with other messages.
        /// </summary>
        /// <remarks>
        /// The semaphore is intentionally not disposed. It holds no wait handle unless one is requested, and a disposed semaphore would
        /// throw in a send that is still waiting.
        /// </remarks>
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        /// <summary>
        /// The ordered event queue of the current connection.
        /// </summary>
        private volatile ConnectionEventQueue? _eventQueue;

        /// <summary>
        /// The backing field of <see cref="DisconnectOrigin"/>. It is written by the receive loop and by the thread that closes the connection,
        /// so every access goes through <see cref="Volatile"/> or <see cref="Interlocked"/>.
        /// </summary>
        private int _disconnectOrigin = (int)DisconnectOrigin.Unknown;

        /// <inheritdoc/>
        public DisconnectOrigin DisconnectOrigin
        {
            get => (DisconnectOrigin)Volatile.Read(ref _disconnectOrigin);
            private protected set => Volatile.Write(ref _disconnectOrigin, (int)value);
        }

        /// <summary>
        /// Records why the connection ended, unless the close was started locally. A local close wins, because the disconnected event is
        /// only raised for a connection that was not closed on purpose. The follow-up failures of such a close (an aborted socket, a
        /// canceled read) are no new reason.
        /// </summary>
        /// <param name="origin">The origin to record.</param>
        private void SetDisconnectOriginUnlessLocal(DisconnectOrigin origin)
        {
            int current;
            do
            {
                current = Volatile.Read(ref _disconnectOrigin);
                if (current == (int)DisconnectOrigin.Local)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref _disconnectOrigin, (int)origin, current) != current);
        }

        /// <summary>
        /// Closes the WebSocket within <see cref="SimpleWebSocketBaseOptions.CloseTimeout"/>. A peer that does not complete the close handshake
        /// in time is aborted; the receive loop of the connection then ends and releases the connection.
        /// </summary>
        /// <param name="webSocket">The WebSocket to close.</param>
        /// <param name="closeStatus">The close status to send.</param>
        /// <param name="statusDescription">The close description to send.</param>
        /// <param name="cancellationToken">A token to cancel the close. Its cancellation is passed on, it does not count as a timeout.</param>
        /// <returns><c>true</c> if the close handshake completed. <c>false</c> if the peer did not answer in time and the connection was aborted.</returns>
        private protected async Task<bool> CloseWebSocketAsync(IWebSocket webSocket, WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            var timeout = _options.CloseTimeout;
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                timeoutSource.CancelAfter(timeout);
            }

            try
            {
                await webSocket.CloseAsync(closeStatus, statusDescription, timeoutSource.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutSource.IsCancellationRequested)
            {
                _logger?.LogWarning("The peer did not complete the close handshake within {timeout}. The connection is aborted.", timeout);
                AbortQuietly(webSocket);
                return false;
            }
            catch (Exception exception) when (CloseHandshakeWasCompleted(webSocket))
            {
                // The close frame of the peer was received by the receive loop (CloseAsync waits for it too), and the loop then ended and
                // released the connection before CloseAsync could look at the result: it canceled the connection token (our token is linked to it)
                // or disposed the WebSocket ("Aborted" with an ObjectDisposedException inside). The close handshake is complete anyway.
                // This has to be checked before the cancellation below, because the token of the connection is among the cancellation sources.
                _logger?.LogDebug(exception, "The connection was released while the close was ending. The close handshake had completed.");
                return true;
            }
            catch when (cancellationToken.IsCancellationRequested)
            {
                // A canceled close leaves the connection half closed. Nobody is going to finish it.
                AbortQuietly(webSocket);
                throw;
            }
        }

        /// <summary>
        /// Tells whether the peer answered the close handshake and the WebSocket is already finished (closed or aborted/disposed afterwards).
        /// </summary>
        private static bool CloseHandshakeWasCompleted(IWebSocket webSocket)
            => webSocket.CloseStatus != null && webSocket.State is WebSocketState.Closed or WebSocketState.Aborted;

        /// <summary>
        /// Finds the first <see cref="WebSocketException"/> in an exception and its inner exceptions, including those of an aggregate exception.
        /// </summary>
        private static WebSocketException? FindWebSocketException(Exception? exception)
        {
            switch (exception)
            {
                case null:
                    return null;
                case WebSocketException webSocketException:
                    return webSocketException;
                case AggregateException aggregate:
                    return aggregate.InnerExceptions.Select(FindWebSocketException).FirstOrDefault(found => found != null);
                default:
                    return FindWebSocketException(exception.InnerException);
            }
        }

        private static void AbortQuietly(IWebSocket webSocket)
        {
            try
            {
                webSocket.Abort();
            }
            catch
            {
                // The socket is already gone
            }
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SimpleWebSocketBase"/> class.
        /// </summary>
        /// <param name="options">The options for the logic implemented in this base class</param>
        /// <param name="logger">The logger for the simple web socket base</param>
        private protected SimpleWebSocketBase(SimpleWebSocketBaseOptions options, ILogger? logger = null)
            : this(options, new MessageDispatcher(), logger) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="SimpleWebSocketBase"/> class.
        /// </summary>
        /// <param name="options">The options for the logic implemented in this base class</param>
        /// <param name="messageDispatcher">The message dispatcher to use for dispatching messages</param>
        /// <param name="logger">The logger for the simple web socket base</param>
        private protected SimpleWebSocketBase(SimpleWebSocketBaseOptions options, IMessageDispatcher messageDispatcher, ILogger? logger = null)
        {
            _options = options;
            _messageDispatcher = messageDispatcher;
            _logger = logger;
            _binaryMessageProcessorFactory = new BinaryMessageProcessorFactory(options, messageDispatcher);
        }

        /// <summary>
        /// Updates the base with a new WebSocket.
        /// </summary>
        /// <param name="webSocket">The web socket to use.</param>
        internal void UseWebSocket(IWebSocket? webSocket)
        {
            ArgumentNullException.ThrowIfNull(webSocket);
            WebSocket = webSocket;

            // Every connection gets its own queue. A queue of a previous connection still runs its remaining items.
            var previous = Interlocked.Exchange(ref _eventQueue, new ConnectionEventQueue(_options.EventQueueCapacity, _logger));
            previous?.Complete();
        }

        /// <summary>
        /// Adds an event to the ordered queue of this connection. Waits while the queue is full.
        /// </summary>
        /// <param name="raise">The action that raises the event.</param>
        /// <param name="cancellationToken">A token to cancel waiting for free capacity.</param>
        /// <param name="onDropped">Called when the event is not queued because the connection has no queue or it is already completed. Lets the
        /// caller release resources that the event would have carried.</param>
        /// <returns>A task that completes when the event is queued.</returns>
        internal async ValueTask EnqueueEventAsync(Action raise, CancellationToken cancellationToken, Action? onDropped = null)
        {
            var queue = _eventQueue;
            if (queue == null || !await queue.EnqueueAsync(raise, cancellationToken).ConfigureAwait(false))
            {
                onDropped?.Invoke();
            }
        }

        private protected async Task SendDataAsync(byte[] data, WebSocketMessageType messageType = WebSocketMessageType.Binary, CancellationToken cancellationToken = default)
        {
            EnsureWebSocketInitialized();

            using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);

            try
            {
                await _sendLock.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
                try
                {
                    await WebSocket.SendAsync(data.AsMemory(), messageType, true, linkedTokenSource.Token).ConfigureAwait(false);
                }
                finally
                {
                    _sendLock.Release();
                }
                _logger?.LogDebug("{MessageType} message sent, length: {length} bytes", Enum.GetName(messageType), data.Length);
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "Error sending binary message");
                throw new WebSocketClientException(message: "An Error occurred sending a message.", innerException: exception);
            }
        }

        private protected async Task SendFileAsync(string filePath, int sendFileBufferSize, CancellationToken cancellationToken = default)
        {
            EnsureWebSocketInitialized();

            using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancellationTokenSource.Token);

            byte[] buffer = ArrayPool<byte>.Shared.Rent(sendFileBufferSize);
            var lockTaken = false;
            try
            {
                // The lock covers all frames of the file, so no other message is sent in between.
                await _sendLock.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
                lockTaken = true;

                using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read);
                int bytesRead;
                bool endOfMessage = false;

                while (!endOfMessage)
                {
                    bytesRead = await fileStream.ReadAsync(buffer, linkedTokenSource.Token).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    endOfMessage = fileStream.Position == fileStream.Length;
                    await WebSocket.SendAsync(new Memory<byte>(buffer, 0, bytesRead), WebSocketMessageType.Binary, endOfMessage, linkedTokenSource.Token).ConfigureAwait(false);
                }
                _logger?.LogDebug("File sent: {filePath}", filePath);
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "Error while sending a message.");
                throw new WebSocketClientException(message: "Error sending file", innerException: exception);
            }
            finally
            {
                if (lockTaken) _sendLock.Release();
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// Processes incoming WebSocket messages asynchronously.
        /// </summary>
        /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">Thrown if the WebSocket is not initialized or if a file stream is unexpectedly null for a binary message.</exception>
        internal async Task ProcessWebSocketMessagesAsync(CancellationToken cancellationToken)
        {
            EnsureWebSocketInitialized();

            // The loop belongs to this connection. A later connection of the same instance must not change what it reads from.
            var webSocket = WebSocket;
            string? closeStatusDescription = null;
            var chunkSize = _options.ChunkSize > 0 ? _options.ChunkSize : (4 * 1024);
            var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            var maxTextBytes = _options.MaxTextBytes;
            var maxMessageBytes = _options.MaxMessageBytes;
            IBinaryMessageProcessor? binaryMessageProcessor = null;
            var eventQueue = _eventQueue;

            try
            {
                // A local close that is in flight (CloseSent) is not the end: the reply of the peer, and messages it sent before, still arrive.
                while (webSocket.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    ValueWebSocketReceiveResult result;
                    Decoder? decoder = null;
                    StringBuilder? textBuilder = null;
                    long totalTextBytes = 0;
                    long totalBytes = 0;

                    do
                    {
                        result = await webSocket.ReceiveAsync(new Memory<byte>(buffer, 0, chunkSize), cancellationToken).ConfigureAwait(false);

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            _logger?.LogDebug("Close message received from remote. Status: {status}, Description: {description}",
                                webSocket.CloseStatus, webSocket.CloseStatusDescription);
                            break;
                        }

                        if (result.Count > 0)
                        {
                            totalBytes += result.Count;
                            if (totalBytes > maxMessageBytes)
                            {
                                SetDisconnectOriginUnlessLocal(DisconnectOrigin.ApplicationError);
                                closeStatusDescription = "Message too large";
                                await CloseWebSocketAsync(webSocket, WebSocketCloseStatus.MessageTooBig, closeStatusDescription, CancellationToken.None).ConfigureAwait(false);
                                return;
                            }

                            if (result.MessageType == WebSocketMessageType.Text)
                            {
                                // Until now we only support this way of receiving text messages
                                // so we do not need a message processor for text messages.

                                totalTextBytes += result.Count;
                                if (totalTextBytes > maxTextBytes)
                                {
                                    SetDisconnectOriginUnlessLocal(DisconnectOrigin.ApplicationError);
                                    closeStatusDescription = "Text message too large";
                                    await CloseWebSocketAsync(webSocket, WebSocketCloseStatus.MessageTooBig, closeStatusDescription, CancellationToken.None).ConfigureAwait(false);
                                    return;
                                }

                                decoder ??= Encoding.UTF8.GetDecoder();
                                textBuilder ??= new StringBuilder();

                                var charCount = decoder.GetCharCount(buffer, 0, result.Count);
                                var charBuffer = ArrayPool<char>.Shared.Rent(charCount);
                                try
                                {
                                    decoder.GetChars(buffer, 0, result.Count, charBuffer, 0);
                                    textBuilder.Append(charBuffer, 0, charCount);
                                }
                                finally
                                {
                                    ArrayPool<char>.Shared.Return(charBuffer);
                                }
                            }
                            else if (result.MessageType == WebSocketMessageType.Binary)
                            {
                                binaryMessageProcessor ??= _binaryMessageProcessorFactory.Create();
                                await binaryMessageProcessor.ProcessBinaryMessageChunkAsync(buffer, result.Count, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeStatusDescription = webSocket.CloseStatusDescription;

                        // If we received a close frame, the remote is initiating the close
                        // so we respond with our own close frame.

                        if (webSocket.State == WebSocketState.CloseReceived)
                        {
                            SetDisconnectOriginUnlessLocal(DisconnectOrigin.Remote);
                            var closeStatus = webSocket.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
                            await CloseWebSocketAsync(webSocket, closeStatus, string.Empty, CancellationToken.None).ConfigureAwait(false);
                        }
                        break;
                    }

                    // An empty message (a frame without payload) has no chunk, so no builder or processor exists yet. It is still a message.
                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var receivedMessage = textBuilder?.ToString() ?? string.Empty;
                        _logger?.LogDebug("Text message received, length: {length} chars", receivedMessage.Length);
                        await _messageDispatcher.DispatchAsync(this, new TextReceivedMessage(receivedMessage), cancellationToken).ConfigureAwait(false);
                    }
                    else if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        binaryMessageProcessor ??= _binaryMessageProcessorFactory.Create();
                        await binaryMessageProcessor.CompleteMessageAsync(this, cancellationToken).ConfigureAwait(false);
                    }

                    // Reset the binary message processor for the next message
                    binaryMessageProcessor = null;
                }
            }
            catch (OperationCanceledException exception)
            {
                // Operation was canceled, likely due to disposal or external cancellation.
                //
                // One case is not a cancellation of ours: the WebSocket aborts itself, for example when the peer does not answer a keep-alive ping
                // within KeepAliveTimeout. A pending read then fails with an OperationCanceledException ("Aborted") whose inner exception has the
                // reason. That is a lost connection, so it must not stay "Unknown" (which would also hide the real reason from the disconnected event).
                if (!cancellationToken.IsCancellationRequested && webSocket.State == WebSocketState.Aborted)
                {
                    // An origin that is already known (a local close, a violated limit) is the better reason.
                    Interlocked.CompareExchange(ref _disconnectOrigin, (int)DisconnectOrigin.Remote, (int)DisconnectOrigin.Unknown);
                    closeStatusDescription = FindWebSocketException(exception)?.Message ?? "The connection was aborted.";
                    _logger?.LogWarning("The connection was aborted: {reason}", closeStatusDescription);
                }
            }
            catch (WebSocketException webSocketException)
            {
                // The WebSocket implementation only uses the two WebSocketErrors 
                // WebSocketError.ConnectionClosedPrematurely and WebSocketError.Faulted

                if (webSocketException.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
                {
                    // The connection was closed by the remote host or due to network issues
                    // We consider this as remote disconnection
                    SetDisconnectOriginUnlessLocal(DisconnectOrigin.Remote);
                    closeStatusDescription = "Connection closed prematurely by the remote host.";
                }
                else if (webSocketException.WebSocketErrorCode == WebSocketError.Faulted)
                {
                    // All other errors are considered protocol errors
                    SetDisconnectOriginUnlessLocal(DisconnectOrigin.ProtocolError);
                    closeStatusDescription = webSocketException.Message;
                }
                else
                {
                    // This should not happen, but just in case
                    SetDisconnectOriginUnlessLocal(DisconnectOrigin.Unknown);
                    closeStatusDescription = webSocketException.Message;
                }
                throw;
            }
            catch (Exception exception)
            {
                SetDisconnectOriginUnlessLocal(DisconnectOrigin.ApplicationError);
                closeStatusDescription = exception.Message;
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);

                // A message that was not completed (limit exceeded, connection lost, canceled) must not leave its resources behind.
                if (binaryMessageProcessor != null)
                {
                    try
                    {
                        await binaryMessageProcessor.AbortAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        _logger?.LogError(exception, "Error discarding an unfinished binary message.");
                    }
                }

                // From here on the queue accepts items without a capacity limit, so the final event can not block.
                eventQueue?.BeginClose();
                try
                {
                    // If the connection was not closed by us, notify about the closed connection.
                    // It is queued behind all other events, so it is always the last one.
                    if (DisconnectOrigin != DisconnectOrigin.Local)
                    {
                        await _messageDispatcher.DispatchAsync(this, new ConnectionClosedMessage(closeStatusDescription), CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    // The consumer raises everything that is still queued and then stops.
                    eventQueue?.Complete();
                }
            }
        }

        [MemberNotNull(nameof(WebSocket))]
        private void EnsureWebSocketInitialized()
        {
            if (WebSocket == null) throw new WebSocketClientException(message: "WebSocket is not initialized");
        }

        private protected void ThrowIfDisposed()
        {
            ObjectDisposedException.ThrowIf(_baseDisposed == 1, this);
        }

        /// <summary>
        /// This is called to dispose the resources used by the SimpleWebSocketBase.
        /// </summary>
        /// <remarks>
        /// This method does not handle any checks for whether the instance is already disposed.
        /// </remarks>
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the resources used by the current instance of the class.
        /// </summary>
        /// <param name="disposing"><see langword="true"/> to release both managed and unmanaged resources; <see langword="false"/> to release
        /// only unmanaged resources. This  is the typical pattern for the Dispose method.</param>
        private protected virtual void Dispose(bool disposing)
        {
            // Ensure this block runs only once.
            if (Interlocked.Exchange(ref _baseDisposed, 1) == 1)
                return;

            if (disposing)
            {
                try
                {
                    _cancellationTokenSource?.Cancel();
                    _eventQueue?.Complete();
                    WebSocket?.Dispose();
                    WebSocket = null;
                }
                catch
                {
                    // Ignore exceptions during dispose
                }
            }
            // no unmanaged resources to release
        }
    }
}
