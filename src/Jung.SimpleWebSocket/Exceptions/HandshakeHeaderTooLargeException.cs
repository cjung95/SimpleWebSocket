// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

namespace Jung.SimpleWebSocket.Exceptions;

/// <summary>
/// Represents an exception that is thrown when the HTTP header section of a WebSocket handshake exceeds the configured limit.
/// </summary>
[Serializable]
public sealed class HandshakeHeaderTooLargeException : WebSocketUpgradeException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HandshakeHeaderTooLargeException"/> class.
    /// </summary>
    /// <param name="maxHeaderBytes">The limit that was exceeded.</param>
    public HandshakeHeaderTooLargeException(int maxHeaderBytes)
        : base($"The handshake headers exceed the limit of {maxHeaderBytes} bytes.")
    {
    }
}
