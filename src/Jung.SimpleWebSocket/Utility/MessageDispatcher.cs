// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Models.Messages;
using System.Diagnostics;

namespace Jung.SimpleWebSocket.Utility
{
    /// <summary>
    /// A dispatcher for messages based on <see cref="MessageBase"/> 
    /// </summary>
    internal class MessageDispatcher : IMessageDispatcher
    {
        private readonly Dictionary<Type, Func<SimpleWebSocketBase, MessageBase, CancellationToken, ValueTask>> _handlers = [];

        /// <inheritdoc/>
        /// <exception cref="ArgumentNullException">Thrown if the handler is null.</exception>"
        public void RegisterHandler<T>(Func<SimpleWebSocketBase, T, CancellationToken, ValueTask> handler) where T : MessageBase
        {
            ArgumentNullException.ThrowIfNull(handler);

            // Wrap the handler so it matches Func<SimpleWebSocketBase, MessageBase, CancellationToken, ValueTask>
            _handlers[typeof(T)] = (sender, message, token) => handler(sender, (T)message, token);
        }

        /// <inheritdoc/>
        public ValueTask DispatchAsync(SimpleWebSocketBase sender, MessageBase message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            if (_handlers.TryGetValue(message.GetType(), out var handler))
            {
                return handler.Invoke(sender, message, cancellationToken);
            }
            else
            {
                // No handler registered for this message type
                Debug.Fail($"No handler registered for message type {message.GetType().Name}");
                return ValueTask.CompletedTask;
            }
        }
    }
}
