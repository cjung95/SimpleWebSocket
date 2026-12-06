// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Wrappers;

namespace Jung.SimpleWebSocket.Contracts
{
    internal interface ITcpListener : IDisposable
    {
        bool IsListening { get; }

        /// <summary>
        /// The port the listener is bound to. Differs from the requested port when port 0 was requested.
        /// </summary>
        int LocalPort { get; }

        void Start();
        Task<TcpClientWrapper> AcceptTcpClientAsync(CancellationToken cancellationToken);
        void Stop();
    }
}
