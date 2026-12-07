// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

namespace Jung.SimpleWebSocket.Models.Messages
{
    internal class BinaryMessageSavedMessage(FileStream fileStream, long length, string tempFilePath, Func<ValueTask> cleanup, Func<ValueTask> discard) : MessageBase
    {
        public FileStream FileStream { get; } = fileStream;
        public long Length { get; } = length;
        public string TempFilePath { get; } = tempFilePath;

        /// <summary>
        /// Called by the consumer when it is finished. Closes the stream and, with <c>AutoDeleteTempFiles</c>, removes the file.
        /// </summary>
        public Func<ValueTask> Cleanup { get; } = cleanup;

        /// <summary>
        /// Called when nobody receives the message. Closes the stream and always removes the file.
        /// </summary>
        public Func<ValueTask> Discard { get; } = discard;
    }
}
