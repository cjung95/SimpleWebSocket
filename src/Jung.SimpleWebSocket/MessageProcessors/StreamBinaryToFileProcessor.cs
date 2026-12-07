// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.Messages;

namespace Jung.SimpleWebSocket.MessageProcessors
{
    /// <summary>
    /// Writes a binary message to a temp file in <see cref="SimpleWebSocketBaseOptions.TempFilesPath"/>.
    /// </summary>
    /// <remarks>
    /// The file belongs to the processor until the message is handed over to the dispatcher. From then on the consumer of the event owns it.
    /// A message that is never handed over is removed by <see cref="AbortAsync"/>.
    /// </remarks>
    internal sealed class StreamBinaryToFileProcessor : IBinaryMessageProcessor
    {
        private readonly SimpleWebSocketBaseOptions _options;
        private readonly IMessageDispatcher _messageDispatcher;
        private readonly string _tempFilePath;
        private readonly FileStream _fileStream;

        /// <summary>
        /// A flag indicating whether the processor no longer owns the file, because it was handed over or aborted.
        /// <para>0 = owns the file, 1 = released</para>
        /// </summary>
        private int _released;

        public StreamBinaryToFileProcessor(SimpleWebSocketBaseOptions options, IMessageDispatcher messageDispatcher)
        {
            _options = options;
            _messageDispatcher = messageDispatcher;

            // create a temp file for this binary message.
            var directory = string.IsNullOrWhiteSpace(_options.TempFilesPath) ? Path.GetTempPath() : _options.TempFilesPath;
            Directory.CreateDirectory(directory);
            _tempFilePath = Path.Combine(directory, $"wsbin_{Guid.NewGuid():N}.tmp");

            var fileOptions = _options.AutoDeleteTempFiles
                ? FileOptions.DeleteOnClose | FileOptions.SequentialScan
                : FileOptions.SequentialScan;

            _fileStream = new FileStream(_tempFilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, _options.FileStreamBufferSize, fileOptions);
        }

        public async Task ProcessBinaryMessageChunkAsync(byte[] buffer, int chunkSize, CancellationToken cancellationToken)
        {
            // write chunk to file
            await _fileStream.WriteAsync(buffer.AsMemory(0, chunkSize), cancellationToken).ConfigureAwait(false);
        }

        public async Task CompleteMessageAsync(SimpleWebSocketBase webSocketBase, CancellationToken cancellationToken)
        {
            // Ensure data is flushed
            await _fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            var length = _fileStream.Length;

            // Prepare an open readable stream positioned at beginning
            _fileStream.Seek(0, SeekOrigin.Begin);

            await _messageDispatcher.DispatchAsync(webSocketBase, new BinaryMessageSavedMessage(_fileStream, length, _tempFilePath, CleanupAsync, DiscardAsync), cancellationToken).ConfigureAwait(false);

            // The dispatcher queued the message. The consumer owns the file now. If dispatching throws, the file is still ours and AbortAsync removes it.
            Interlocked.Exchange(ref _released, 1);
        }

        public ValueTask AbortAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1)
            {
                return ValueTask.CompletedTask;
            }

            CloseAndDelete();
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// The callback for the consumer: closes the stream. The file is removed with it when <see cref="SimpleWebSocketBaseOptions.AutoDeleteTempFiles"/> is set.
        /// </summary>
        private ValueTask CleanupAsync()
        {
            try
            {
                // If DeleteOnClose was used the file will be removed when disposed
                _fileStream.Dispose();
                return ValueTask.CompletedTask;
            }
            catch (Exception ex)
            {
                return ValueTask.FromException(ex);
            }
        }

        /// <summary>
        /// The callback for a message nobody receives: closes the stream and always removes the file.
        /// </summary>
        private ValueTask DiscardAsync()
        {
            try
            {
                CloseAndDelete();
                return ValueTask.CompletedTask;
            }
            catch (Exception ex)
            {
                return ValueTask.FromException(ex);
            }
        }

        /// <summary>
        /// Closes the stream and removes the file, no matter how <see cref="SimpleWebSocketBaseOptions.AutoDeleteTempFiles"/> is set.
        /// </summary>
        private void CloseAndDelete()
        {
            try
            {
                _fileStream.Dispose();
            }
            finally
            {
                // Without DeleteOnClose the file is still there.
                if (File.Exists(_tempFilePath))
                {
                    File.Delete(_tempFilePath);
                }
            }
        }
    }
}
