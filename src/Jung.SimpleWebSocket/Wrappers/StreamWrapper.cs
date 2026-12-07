// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;

namespace Jung.SimpleWebSocket.Wrappers
{
    /// <summary>
    /// Wraps a <see cref="System.IO.Stream"/> (a network stream or a TLS stream on top of it) as <see cref="INetworkStream"/>.
    /// </summary>
    /// <param name="stream">The stream to wrap.</param>
    internal class StreamWrapper(Stream stream) : INetworkStream
    {
        /// <inheritdoc/>
        public Stream Stream => stream;

        /// <inheritdoc/>
        public void Dispose()
        {
            stream.Dispose();
        }

        /// <inheritdoc/>
        public async ValueTask<int> ReadAsync(byte[] buffer, CancellationToken cancellationToken)
        {
            return await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public ValueTask WriteAsync(byte[] responseBytes, CancellationToken cancellationToken)
        {
            return stream.WriteAsync(responseBytes, cancellationToken);
        }
    }
}
