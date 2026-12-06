// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using System.Net;
using System.Net.Sockets;

namespace Jung.SimpleWebSocket.Wrappers
{
    internal class TcpClientWrapper : TcpClient, ITcpClient
    {
        /// <summary>
        /// Creates a new instance of the <see cref="TcpClientWrapper"/> class.
        /// </summary>
        internal TcpClientWrapper() : base()
        {
        }

        /// <summary>
        /// Creates a new instance of the <see cref="TcpClientWrapper"/> class.
        /// </summary>
        /// <param name="socket">The socket that should be used for the <see cref="TcpClientWrapper"/></param>
        internal TcpClientWrapper(Socket socket) : base()
        {
            // The parameterless constructor allocates its own socket. Release it, because it is replaced by the accepted one.
            Client?.Dispose();
            Client = socket;
        }

        /// <inheritdoc/>
        public EndPoint? RemoteEndPoint => Client.RemoteEndPoint;

        /// <inheritdoc/>
        public new INetworkStream GetStream()
        {
            var stream = base.GetStream();
            return new NetworkStreamWrapper(stream);
        }
    }
}