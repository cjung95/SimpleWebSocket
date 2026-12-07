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
        protected CancellationTokenSource _cancellationTokenSource = new();

        /// <summary>
        /// The options for the WebSocket Base.
        /// </summary>
        protected readonly SimpleWebSocketBaseOptions _options;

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
        protected int _baseDisposed;

        /// <summary>
        /// Represents a factory responsible for creating instances of binary message processors.
        /// </summary>
        private readonly BinaryMessageProcessorFactory _binaryMessageProcessorFactory;

        /// <summary>
        /// The logger to write internal log messages.
        /// </summary>
        protected readonly ILogger? _logger;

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

        /// <inheritdoc/>
        public DisconnectOrigin DisconnectOrigin { get; protected set; } = DisconnectOrigin.Unknown;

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

        private protected async Task SendDataAsync(byte[] data, WebSocketMessageType messageType = WebSocketMessageType.Binary, CancellationToken? cancellationToken = null)
        {
            EnsureWebSocketInitialized();

            cancellationToken ??= CancellationToken.None;
            using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken.Value, _cancellationTokenSource.Token);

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

        private protected async Task SendFileAsync(string filePath, int sendFileBufferSize, CancellationToken? cancellationToken = null)
        {
            EnsureWebSocketInitialized();

            cancellationToken ??= CancellationToken.None;
            using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken.Value, _cancellationTokenSource.Token);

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
                while (webSocket.State == WebSocketState.Open)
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
                                DisconnectOrigin = DisconnectOrigin.ApplicationError;
                                closeStatusDescription = "Message too large";
                                await webSocket.CloseAsync(WebSocketCloseStatus.MessageTooBig, closeStatusDescription, CancellationToken.None).ConfigureAwait(false);
                                return;
                            }

                            if (result.MessageType == WebSocketMessageType.Text)
                            {
                                // Until now we only support this way of receiving text messages
                                // so we do not need a message processor for text messages.

                                totalTextBytes += result.Count;
                                if (totalTextBytes > maxTextBytes)
                                {
                                    DisconnectOrigin = DisconnectOrigin.ApplicationError;
                                    closeStatusDescription = "Text message too large";
                                    await webSocket.CloseAsync(WebSocketCloseStatus.MessageTooBig, closeStatusDescription, CancellationToken.None).ConfigureAwait(false);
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
                            DisconnectOrigin = DisconnectOrigin.Remote;
                            var closeStatus = webSocket.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
                            await webSocket.CloseAsync(closeStatus, string.Empty, CancellationToken.None).ConfigureAwait(false);
                        }
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Text && textBuilder != null)
                    {
                        var receivedMessage = textBuilder.ToString();
                        _logger?.LogDebug("Text message received, length: {length} chars", receivedMessage.Length);
                        await _messageDispatcher.DispatchAsync(this, new TextReceivedMessage(receivedMessage), cancellationToken).ConfigureAwait(false);
                    }
                    else if (result.MessageType == WebSocketMessageType.Binary && binaryMessageProcessor != null)
                    {
                        await binaryMessageProcessor.CompleteMessageAsync(this, cancellationToken).ConfigureAwait(false);
                    }

                    // Reset the binary message processor for the next message
                    binaryMessageProcessor = null;
                }
            }
            catch (OperationCanceledException)
            {
                // Operation was canceled, likely due to disposal or external cancellation
            }
            catch (WebSocketException webSocketException)
            {
                // The WebSocket implementation only uses the two WebSocketErrors 
                // WebSocketError.ConnectionClosedPrematurely and WebSocketError.Faulted

                if (webSocketException.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
                {
                    // The connection was closed by the remote host or due to network issues
                    // We consider this as remote disconnection
                    DisconnectOrigin = DisconnectOrigin.Remote;
                    closeStatusDescription = "Connection closed prematurely by the remote host.";
                }
                else if (webSocketException.WebSocketErrorCode == WebSocketError.Faulted)
                {
                    // All other errors are considered protocol errors
                    DisconnectOrigin = DisconnectOrigin.ProtocolError;
                    closeStatusDescription = webSocketException.Message;
                }
                else
                {
                    // This should not happen, but just in case
                    DisconnectOrigin = DisconnectOrigin.Unknown;
                    closeStatusDescription = webSocketException.Message;
                }
                throw;
            }
            catch (Exception exception)
            {
                DisconnectOrigin = DisconnectOrigin.ApplicationError;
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
        protected virtual void Dispose(bool disposing)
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
