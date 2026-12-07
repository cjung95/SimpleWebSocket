// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

namespace Jung.SimpleWebSocket.Exceptions
{
    /// <summary>
    /// Exception thrown when a client with the same id already exists in the client list.
    /// </summary>
    public class ClientIdAlreadyExistsException : WebSocketServerException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ClientIdAlreadyExistsException"/> class with a specified error message.
        /// </summary>
        /// <param name="message">The message to display when the exception is thrown.</param>
        public ClientIdAlreadyExistsException(string message) : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ClientIdAlreadyExistsException"/> class with a specified error message and a reference to the
        /// inner exception that is the cause of this exception.
        /// </summary>
        /// <param name="message">The message to display when the exception is thrown.</param>
        /// <param name="innerException">The exception that is the cause of the current exception.</param>
        public ClientIdAlreadyExistsException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }
}
