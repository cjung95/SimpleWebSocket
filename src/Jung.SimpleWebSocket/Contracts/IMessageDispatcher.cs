// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Models.Messages;

namespace Jung.SimpleWebSocket.Contracts
{
    /// <summary>
    /// Defines the contract for a message dispatcher based on <see cref="MessageBase"/>.
    /// </summary>
    internal interface IMessageDispatcher
    {
        /// <summary>
        /// Registers a handler for a specific message type.
        /// </summary>
        /// <typeparam name="T">The type of message to handle.</typeparam>
        /// <param name="handler">The handler to register.</param>
        void RegisterHandler<T>(Func<SimpleWebSocketBase, T, CancellationToken, ValueTask> handler) where T : MessageBase;


        /// <summary>
        /// Dispatches the given message to the appropriate handler based on its type.
        /// </summary>
        /// <param name="sender">The sender of the message.</param>
        /// <param name="message">The message to send.</param>
        /// <param name="cancellationToken">A token to cancel waiting for free capacity in the event queue.</param>
        /// <returns>A task that completes when the handler is done.</returns>
        ValueTask DispatchAsync(SimpleWebSocketBase sender, MessageBase message, CancellationToken cancellationToken);
    }
}
