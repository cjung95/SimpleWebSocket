// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;

namespace Jung.SimpleWebSocket.Models
{
    /// <summary>
    /// 
    /// </summary>
    public abstract class SimpleWebSocketBaseOptions
    {
        /// <summary>
        /// Which message processing implementation to use.
        /// </summary>
        /// <remarks>
        /// Depending on your choice here, a different event is raised when a full binary message is received:
        /// <list type="bullet">
        /// <item> <see cref="BinaryMessageProcessingMode.InMemory"/>: <see cref="IWebSocketServer.BinaryMessageReceived"/></item>
        /// <item> <see cref="BinaryMessageProcessingMode.StreamBinaryToFile"/>: <see cref="IWebSocketServer.BinaryMessageSaved"/></item>
        /// </list>
        /// </remarks>
        public BinaryMessageProcessingMode MessageProcessingMode { get; set; } = BinaryMessageProcessingMode.InMemory;

        /// <summary>
        /// Chunk size in byte used for the socket read buffer. Default 4KB.
        /// </summary>
        public int ChunkSize { get; set; } = 4 * 1024;

        /// <summary>
        /// Maximum bytes allowed for any single message (in-memory &amp; stream guard).
        /// Tune according to your environment to avoid DoS / OOM. Default 50MB.
        /// </summary>
        public long MaxMessageBytes { get; set; } = 50L * 1024 * 1024;

        /// <summary>
        /// Maximum bytes allowed for text messages in streaming mode. Default 10MB.
        /// </summary>
        public long MaxTextBytes { get; set; } = 10L * 1024 * 1024;

        /// <summary>
        /// Initial capacity used when accumulating binary messages in memory. Default 8KB.
        /// </summary>
        /// <remarks>
        /// Relevant only when <see cref="MessageProcessingMode"/> is <see cref="BinaryMessageProcessingMode.InMemory"/>.
        /// </remarks>
        public int InMemoryInitialBuffer { get; set; } = 8 * 1024;

        /// <summary>
        /// FileStream internal buffer size in byte when streaming binary messages to disk. Default 4KB.
        /// </summary>
        /// <remarks>
        /// Relevant only when <see cref="MessageProcessingMode"/> is <see cref="BinaryMessageProcessingMode.StreamBinaryToFile"/>.
        /// </remarks>
        public int FileStreamBufferSize { get; set; } = 4 * 1024;

        /// <summary>
        /// If true, temp files created for streamed binary messages are deleted as soon as their stream is closed. Default true.
        /// </summary>
        /// <remarks>
        /// Relevant only when <see cref="MessageProcessingMode"/> is <see cref="BinaryMessageProcessingMode.StreamBinaryToFile"/>.
        /// <para>
        /// The stream is closed when the handler of the event calls <c>CompleteProcessingAsync</c> on the event arguments. The handler must call it,
        /// also when it fails; otherwise the stream stays open and the file is only removed when the stream is finalized by the garbage collector.
        /// If you set this to false, the file stays on disk after <c>CompleteProcessingAsync</c> and you are responsible for deleting it.
        /// </para>
        /// <para>
        /// Independent of this option, the library removes the file itself when it is not handed to a handler: when the connection ends in
        /// the middle of a message, when a size limit is exceeded, or when the event has no subscriber.
        /// </para>
        /// </remarks>
        public bool AutoDeleteTempFiles { get; set; } = true;

        /// <summary>
        /// The directory where temp files for streamed binary messages are created. Defaults to the system temp path.
        /// </summary>
        /// <remarks>
        /// The directory is created if it does not exist. An empty value means the system temp path.
        /// Relevant only when <see cref="MessageProcessingMode"/> is <see cref="BinaryMessageProcessingMode.StreamBinaryToFile"/>.
        /// </remarks>
        public string TempFilesPath { get; set; } = Path.GetTempPath();

        /// <summary>
        /// The size of the buffer used when sending files. Defaults to 8192 bytes.
        /// </summary>
        public int SendFileBufferSize { get; set; } = 8192;

        /// <summary>
        /// Maximum size in bytes of the HTTP header section of the WebSocket handshake. Default 16KB.
        /// </summary>
        /// <remarks>
        /// The server answers an oversized request with 431 and closes the connection. The client throws a <see cref="Exceptions.HandshakeHeaderTooLargeException"/>.
        /// </remarks>
        public int MaxHandshakeHeaderBytes { get; set; } = 16 * 1024;

        /// <summary>
        /// Maximum time allowed for the WebSocket handshake. Default 10 seconds.
        /// </summary>
        /// <remarks>
        /// Use <see cref="Timeout.InfiniteTimeSpan"/> to disable the timeout.
        /// </remarks>
        public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

        private int _eventQueueCapacity = 100;

        /// <summary>
        /// Maximum number of received events that wait for their handlers, per connection. Default 100.
        /// </summary>
        /// <remarks>
        /// Events of one connection are raised one after another, in the order they were received. While the queue is full, the
        /// connection stops reading from the socket until a handler has finished (backpressure). A handler must therefore not block
        /// synchronously on something that needs the connection to read, such as a disconnect.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is less than 1.</exception>
        public int EventQueueCapacity
        {
            get => _eventQueueCapacity;
            set
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
                _eventQueueCapacity = value;
            }
        }
    }
}
