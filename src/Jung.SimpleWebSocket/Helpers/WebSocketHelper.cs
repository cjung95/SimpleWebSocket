// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Wrappers;
using System.Net.WebSockets;

namespace Jung.SimpleWebSocket.Helpers;

internal class WebSocketHelper
{
    /// <summary>
    /// Creates a WebSocket on a stream that has completed the upgrade handshake.
    /// </summary>
    /// <param name="stream">The stream to use.</param>
    /// <param name="isServer">Whether the WebSocket acts as server.</param>
    /// <param name="protocol">The negotiated subprotocol, if any.</param>
    /// <param name="keepAliveInterval">The interval of the keep-alive pings. <see cref="Timeout.InfiniteTimeSpan"/> or zero disables them.</param>
    /// <param name="keepAliveTimeout">The time to wait for the answer to a ping before the connection is aborted.
    /// <see cref="Timeout.InfiniteTimeSpan"/> disables the check.</param>
    internal virtual IWebSocket CreateFromStream(Stream stream, bool isServer, string? protocol, TimeSpan keepAliveInterval, TimeSpan keepAliveTimeout)
    {
        var webSocket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = isServer,
            SubProtocol = protocol,
            KeepAliveInterval = keepAliveInterval,
            KeepAliveTimeout = keepAliveTimeout
        });
        return new WebSocketWrapper(webSocket);
    }
}
