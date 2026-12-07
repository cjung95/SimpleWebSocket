// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Models;
using NUnit.Framework;
using System.Net;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// A message without payload is still a message. It was found by the Autobahn TestSuite (cases 1.1.1, 1.2.1, 6.1.1, 6.1.2, 9.7.1, 9.8.1) that
    /// such messages were dropped without an event.
    /// </summary>
    [TestFixture]
    public class EmptyMessageTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);

        [Test]
        public async Task EmptyTextMessage_IsDeliveredInBothDirections()
        {
            using var server = new SimpleWebSocketServer(new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 });
            var serverReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += async (_, e) =>
            {
                serverReceived.TrySetResult(e.Message);
                await server.GetClientById(e.ClientId).SendTextMessageAsync(e.Message);
            };
            server.Start();

            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = server.Port });
            var clientReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.MessageReceived += (_, e) => clientReceived.TrySetResult(e.Message);
            await client.ConnectAsync();

            await client.SendTextMessageAsync(string.Empty);

            Assert.That(await serverReceived.Task.WaitAsync(_wait), Is.Empty);
            Assert.That(await clientReceived.Task.WaitAsync(_wait), Is.Empty);
            await client.DisconnectAsync();
        }

        [Test]
        public async Task EmptyBinaryMessage_InMemory_IsDeliveredInBothDirections()
        {
            using var server = new SimpleWebSocketServer(new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 });
            var serverReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.BinaryMessageReceived += async (_, e) =>
            {
                serverReceived.TrySetResult(e.Message);
                await server.GetClientById(e.ClientId).SendBinaryDataAsync(e.Message);
            };
            server.Start();

            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = server.Port });
            var clientReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.BinaryMessageReceived += (_, e) => clientReceived.TrySetResult(e.Message);
            await client.ConnectAsync();

            await client.SendBinaryDataAsync([]);

            Assert.That(await serverReceived.Task.WaitAsync(_wait), Is.Empty);
            Assert.That(await clientReceived.Task.WaitAsync(_wait), Is.Empty);
            await client.DisconnectAsync();
        }

        [Test]
        public async Task EmptyBinaryMessage_StreamToFile_IsDeliveredAndLeavesNoFile()
        {
            var directory = Path.Combine(Path.GetTempPath(), "wsempty_" + Guid.NewGuid().ToString("n"));
            try
            {
                using var server = new SimpleWebSocketServer(new SimpleWebSocketServerOptions
                {
                    LocalIpAddress = IPAddress.Loopback,
                    Port = 0,
                    MessageProcessingMode = BinaryMessageProcessingMode.StreamBinaryToFile,
                    TempFilesPath = directory
                });
                var saved = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                server.BinaryMessageSaved += async (_, e) =>
                {
                    saved.TrySetResult(e.Length);
                    await e.CompleteProcessingAsync();
                };
                server.Start();

                using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = server.Port });
                await client.ConnectAsync();
                await client.SendBinaryDataAsync([]);

                Assert.That(await saved.Task.WaitAsync(_wait), Is.Zero);
                await client.DisconnectAsync();
                Assert.That(Directory.GetFiles(directory), Is.Empty);
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }
    }
}
