// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.MessageProcessors;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.Messages;
using Jung.SimpleWebSocket.Utility;
using Moq;
using NUnit.Framework;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Tests for the temp files of <see cref="BinaryMessageProcessingMode.StreamBinaryToFile"/>.
    /// </summary>
    [TestFixture]
    public class TempFileTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);
        private string _tempDirectory = null!;

        [SetUp]
        public void SetUp()
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), "wstest_" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempDirectory)) Directory.Delete(_tempDirectory, recursive: true);
            }
            catch (IOException)
            {
                // A test failed and left a file open. The temp folder is cleaned by the system eventually.
            }
        }

        private string[] TempFiles() => Directory.Exists(_tempDirectory) ? Directory.GetFiles(_tempDirectory) : [];

        private SimpleWebSocketServer StartServer(bool autoDelete, Action<SimpleWebSocketServerOptions>? configure = null)
        {
            var options = new SimpleWebSocketServerOptions
            {
                LocalIpAddress = IPAddress.Loopback,
                Port = 0,
                MessageProcessingMode = BinaryMessageProcessingMode.StreamBinaryToFile,
                TempFilesPath = _tempDirectory,
                AutoDeleteTempFiles = autoDelete,
            };
            configure?.Invoke(options);
            var server = new SimpleWebSocketServer(options);
            server.Start();
            return server;
        }

        private static SimpleWebSocketClient CreateClient(int port) =>
            new(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = port });

        private static async Task WaitUntilAsync(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + _wait;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for: {what}");
                await Task.Delay(10);
            }
        }

        private static Mock<IMessageDispatcher> CreateDispatcher(Action<MessageBase>? onDispatch = null)
        {
            var dispatcher = new Mock<IMessageDispatcher>();
            dispatcher.Setup(d => d.DispatchAsync(It.IsAny<SimpleWebSocketBase>(), It.IsAny<MessageBase>(), It.IsAny<CancellationToken>()))
                .Returns((SimpleWebSocketBase _, MessageBase message, CancellationToken _) =>
                {
                    onDispatch?.Invoke(message);
                    return ValueTask.CompletedTask;
                });
            return dispatcher;
        }

        private static SimpleWebSocketClient UnconnectedClient() =>
            new(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback });

        /// <summary>
        /// Connects a raw TCP client, performs the handshake and returns the open connection.
        /// </summary>
        private static async Task<TcpClient> ConnectRawAsync(int port)
        {
            var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, port);
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var request = "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
                          $"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\n\r\n";
            var stream = raw.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

            var response = new StringBuilder();
            var buffer = new byte[1];
            while (!response.ToString().EndsWith("\r\n\r\n"))
            {
                if (await stream.ReadAsync(buffer).AsTask().WaitAsync(_wait) == 0) Assert.Fail("The server closed the connection during the handshake.");
                response.Append((char)buffer[0]);
            }
            Assert.That(response.ToString(), Does.StartWith("HTTP/1.1 101"));
            return raw;
        }

        /// <summary>
        /// A masked binary frame. <paramref name="fin"/> false makes the message continue in a later frame.
        /// </summary>
        private static byte[] BinaryFrame(int payloadLength, bool fin)
        {
            byte[] frame = [(byte)(fin ? 0x82 : 0x02), (byte)(0x80 | payloadLength), 0, 0, 0, 0];
            return [.. frame, .. new byte[payloadLength]];
        }

        #region Options

        [Test]
        public void AutoDeleteTempFiles_DefaultsToTrue()
        {
            Assert.That(new SimpleWebSocketServerOptions().AutoDeleteTempFiles, Is.True);
            Assert.That(new SimpleWebSocketClientOptions().AutoDeleteTempFiles, Is.True);
        }

        #endregion

        #region Processor

        [Test]
        public async Task Processor_UsesTempFilesPath_AndCreatesTheDirectory()
        {
            var options = new SimpleWebSocketClientOptions { TempFilesPath = _tempDirectory };
            var processor = new StreamBinaryToFileProcessor(options, CreateDispatcher().Object);

            await processor.ProcessBinaryMessageChunkAsync([1, 2, 3], 3, CancellationToken.None);

            Assert.That(TempFiles(), Has.Length.EqualTo(1));
            Assert.That(Path.GetDirectoryName(TempFiles()[0]), Is.EqualTo(_tempDirectory));
            await processor.AbortAsync();
        }

        [Test]
        public async Task Processor_EmptyTempFilesPath_FallsBackToSystemTempPath()
        {
            var options = new SimpleWebSocketClientOptions { TempFilesPath = "" };
            MessageBase? message = null;
            var processor = new StreamBinaryToFileProcessor(options, CreateDispatcher(m => message = m).Object);

            await processor.ProcessBinaryMessageChunkAsync([1], 1, CancellationToken.None);
            await processor.CompleteMessageAsync(UnconnectedClient(), CancellationToken.None);

            var saved = (BinaryMessageSavedMessage)message!;
            Assert.That(Path.GetDirectoryName(saved.TempFilePath), Is.EqualTo(Path.TrimEndingDirectorySeparator(Path.GetTempPath())));
            await saved.Discard();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Processor_Abort_RemovesTheFile(bool autoDelete)
        {
            var options = new SimpleWebSocketClientOptions { TempFilesPath = _tempDirectory, AutoDeleteTempFiles = autoDelete };
            var processor = new StreamBinaryToFileProcessor(options, CreateDispatcher().Object);
            await processor.ProcessBinaryMessageChunkAsync([1, 2, 3], 3, CancellationToken.None);
            Assert.That(TempFiles(), Has.Length.EqualTo(1));

            await processor.AbortAsync();
            await processor.AbortAsync(); // idempotent

            Assert.That(TempFiles(), Is.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Processor_AbortAfterHandOver_KeepsTheFileForTheConsumer(bool autoDelete)
        {
            MessageBase? message = null;
            var options = new SimpleWebSocketClientOptions { TempFilesPath = _tempDirectory, AutoDeleteTempFiles = autoDelete };
            var processor = new StreamBinaryToFileProcessor(options, CreateDispatcher(m => message = m).Object);
            await processor.ProcessBinaryMessageChunkAsync([1, 2, 3], 3, CancellationToken.None);
            await processor.CompleteMessageAsync(UnconnectedClient(), CancellationToken.None);

            await processor.AbortAsync();

            var saved = (BinaryMessageSavedMessage)message!;
            Assert.That(TempFiles(), Has.Length.EqualTo(1), "the consumer owns the file now");
            Assert.That(saved.FileStream.CanRead, Is.True);

            await saved.Cleanup();
            Assert.That(TempFiles(), Has.Length.EqualTo(autoDelete ? 0 : 1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Processor_DispatchFails_AbortRemovesTheFile(bool autoDelete)
        {
            var dispatcher = new Mock<IMessageDispatcher>();
            dispatcher.Setup(d => d.DispatchAsync(It.IsAny<SimpleWebSocketBase>(), It.IsAny<MessageBase>(), It.IsAny<CancellationToken>()))
                .Returns(ValueTask.FromCanceled(new CancellationToken(true)));
            var options = new SimpleWebSocketClientOptions { TempFilesPath = _tempDirectory, AutoDeleteTempFiles = autoDelete };
            var processor = new StreamBinaryToFileProcessor(options, dispatcher.Object);
            await processor.ProcessBinaryMessageChunkAsync([1, 2, 3], 3, CancellationToken.None);

            Assert.That(async () => await processor.CompleteMessageAsync(UnconnectedClient(), CancellationToken.None), Throws.InstanceOf<OperationCanceledException>());
            await processor.AbortAsync();

            Assert.That(TempFiles(), Is.Empty);
        }

        [Test]
        public async Task Queue_AfterComplete_EnqueueReportsDroppedItem()
        {
            var queue = new ConnectionEventQueue(4, null);
            queue.Complete();

            var queued = await queue.EnqueueAsync(() => { }, CancellationToken.None);

            Assert.That(queued, Is.False);
        }

        [Test]
        public async Task EnqueueEventAsync_WithoutQueue_CallsOnDropped()
        {
            using var client = UnconnectedClient();
            var dropped = 0;

            await client.EnqueueEventAsync(() => Assert.Fail("must not run"), CancellationToken.None, () => dropped++);

            Assert.That(dropped, Is.EqualTo(1));
        }

        #endregion

        #region End to end

        [TestCase(true)]
        [TestCase(false)]
        public async Task Server_ConnectionLostInTheMiddleOfAMessage_LeavesNoTempFile(bool autoDelete)
        {
            using var server = StartServer(autoDelete);
            var saved = 0;
            server.BinaryMessageSaved += (_, _) => Interlocked.Increment(ref saved);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientDisconnected += (_, _) => disconnected.TrySetResult();

            using (var raw = await ConnectRawAsync(server.Port))
            {
                // The first frame of a message that never ends.
                await raw.GetStream().WriteAsync(BinaryFrame(100, fin: false));
                await WaitUntilAsync(() => TempFiles().Length == 1, "the temp file of the unfinished message exists");
            }

            await disconnected.Task.WaitAsync(_wait);
            await WaitUntilAsync(() => TempFiles().Length == 0, "the temp file of the aborted message is removed");
            Assert.That(saved, Is.EqualTo(0));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Server_MessageTooLarge_LeavesNoTempFile(bool autoDelete)
        {
            using var server = StartServer(autoDelete, o =>
            {
                o.ChunkSize = 512;
                o.MaxMessageBytes = 1000;
            });
            using var client = CreateClient(server.Port);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += (_, _) => disconnected.TrySetResult();
            await client.ConnectAsync();

            // The first chunk (512 bytes) is written, the second one exceeds the limit.
            try
            {
                await client.SendBinaryDataAsync(new byte[5000]);
            }
            catch (WebSocketClientException)
            {
                // The server may already have closed the connection while we are still sending.
            }

            await disconnected.Task.WaitAsync(_wait);
            await WaitUntilAsync(() => TempFiles().Length == 0, "the temp file of the rejected message is removed");
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Server_NoSubscriber_LeavesNoTempFile(bool autoDelete)
        {
            using var server = StartServer(autoDelete);
            var textReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, _) => textReceived.TrySetResult();
            using var client = CreateClient(server.Port);
            await client.ConnectAsync();

            await client.SendBinaryDataAsync(new byte[3000]);
            // Events are raised in order, so when the text arrives the binary message was already handled (or discarded).
            await client.SendTextMessageAsync("after the binary message");
            await textReceived.Task.WaitAsync(_wait);

            Assert.That(TempFiles(), Is.Empty);
        }

        [Test]
        public async Task Client_NoSubscriber_LeavesNoTempFile()
        {
            using var server = StartServer(autoDelete: true);
            server.ClientConnected += async (_, args) =>
            {
                var peer = server.GetClientById(args.ClientId);
                await peer.SendBinaryDataAsync(new byte[3000]);
                await peer.SendTextMessageAsync("after the binary message");
            };
            var options = new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = server.Port,
                MessageProcessingMode = BinaryMessageProcessingMode.StreamBinaryToFile,
                TempFilesPath = _tempDirectory,
            };
            using var client = new SimpleWebSocketClient(options);
            var textReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.MessageReceived += (_, _) => textReceived.TrySetResult();

            await client.ConnectAsync();
            await textReceived.Task.WaitAsync(_wait);

            Assert.That(TempFiles(), Is.Empty);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Server_WithSubscriber_FileLivesUntilCompleteProcessing(bool autoDelete)
        {
            using var server = StartServer(autoDelete);
            var firstEvent = new TaskCompletionSource<Models.EventArguments.ClientBinaryMessageSavedArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.BinaryMessageSaved += (_, args) => firstEvent.TrySetResult(args);
            using var client = CreateClient(server.Port);
            await client.ConnectAsync();
            var payload = RandomNumberGenerator.GetBytes(3000);

            await client.SendBinaryDataAsync(payload);
            var args = await firstEvent.Task.WaitAsync(_wait);

            var content = new byte[payload.Length];
            await args.Stream.ReadExactlyAsync(content);
            Assert.That(content, Is.EqualTo(payload));
            Assert.That(TempFiles(), Has.Length.EqualTo(1));
            Assert.That(Path.GetDirectoryName(args.TempFilePath), Is.EqualTo(_tempDirectory));

            await args.CompleteProcessingAsync();

            Assert.That(TempFiles(), Has.Length.EqualTo(autoDelete ? 0 : 1));
        }

        [Test]
        public async Task Server_LargeFileFromSendFileAsync_ArrivesIntactInTheTempFile()
        {
            // Bigger than the chunk size and the send buffer many times over, so the message spans many frames.
            var payload = RandomNumberGenerator.GetBytes(8 * 1024 * 1024);
            var source = Path.Combine(Path.GetTempPath(), "wstest_src_" + Guid.NewGuid().ToString("N"));
            await File.WriteAllBytesAsync(source, payload);
            try
            {
                using var server = StartServer(autoDelete: true, o => o.MaxMessageBytes = 16 * 1024 * 1024);
                var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                server.BinaryMessageSaved += async (_, args) =>
                {
                    try
                    {
                        var content = new byte[args.Length];
                        await args.Stream.ReadExactlyAsync(content);
                        received.TrySetResult(content);
                    }
                    catch (Exception exception)
                    {
                        received.TrySetException(exception);
                    }
                    finally
                    {
                        await args.CompleteProcessingAsync();
                    }
                };
                using var client = CreateClient(server.Port);
                await client.ConnectAsync();

                await client.SendFileAsync(source);
                var content = await received.Task.WaitAsync(_wait);

                Assert.That(content.Length, Is.EqualTo(payload.Length));
                Assert.That(content, Is.EqualTo(payload), "The bytes of the temp file differ from the file that was sent");
                await WaitUntilAsync(() => TempFiles().Length == 0, "the temp file is deleted after CompleteProcessingAsync");
            }
            finally
            {
                File.Delete(source);
            }
        }

        #endregion
    }
}
