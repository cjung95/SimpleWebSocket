// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

namespace Jung.SimpleWebSocket.MessageProcessors
{
    /// <summary>
    /// Processes the chunks of one binary message.
    /// </summary>
    internal interface IBinaryMessageProcessor
    {
        /// <summary>
        /// Called when the last chunk of the message has been processed. Hands the result over to the dispatcher.
        /// </summary>
        /// <param name="webSocketBase">The connection that received the message.</param>
        /// <param name="cancellationToken">A token to cancel waiting for free capacity in the event queue.</param>
        public Task CompleteMessageAsync(SimpleWebSocketBase webSocketBase, CancellationToken cancellationToken);

        /// <summary>
        /// Processes one chunk of the message.
        /// </summary>
        /// <param name="buffer">The buffer that holds the chunk.</param>
        /// <param name="chunkSize">The number of valid bytes in <paramref name="buffer"/>.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public Task ProcessBinaryMessageChunkAsync(byte[] buffer, int chunkSize, CancellationToken cancellationToken);

        /// <summary>
        /// Discards a message that was not handed over, for example because the connection ended in the middle of it.
        /// Releases everything the processor holds. Does nothing when the message was already handed over or aborted.
        /// </summary>
        /// <remarks>
        /// This method never throws.
        /// </remarks>
        public ValueTask AbortAsync();
    }
}
