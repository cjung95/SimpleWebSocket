// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Models;
using NUnit.Framework;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// End-to-end tests of the handshake over real sockets.
    /// </summary>
    [TestFixture]
    public class HandshakeEndToEndTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);

        private static SimpleWebSocketServer StartServer(Action<SimpleWebSocketServerOptions>? configure = null)
        {
            var options = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 };
            configure?.Invoke(options);
            var server = new SimpleWebSocketServer(options);
            server.Start();
            return server;
        }

        private static string UpgradeRequest()
        {
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            return "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
                   $"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\n\r\n";
        }

        [Test]
        public async Task ServerSendsFromInsideClientConnected_ClientReceivesMessage()
        {
            using var server = StartServer();
            server.ClientConnected += async (_, args) =>
                await server.GetClientById(args.ClientId).SendMessageAsync("hello from server");

            for (var i = 0; i < 10; i++)
            {
                using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = server.Port });
                var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.MessageReceived += (_, args) => received.TrySetResult(args.Message);

                await client.ConnectAsync();

                Assert.That(await received.Task.WaitAsync(_wait), Is.EqualTo("hello from server"));
                await client.DisconnectAsync();
            }
        }

        [Test]
        public async Task Server_FrameSentInSameWriteAsRequest_IsDelivered()
        {
            using var server = StartServer();
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, args) => received.TrySetResult(args.Message);

            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            byte[] frame = [0x81, 0x82, 0, 0, 0, 0, (byte)'h', (byte)'i'];
            var request = Encoding.ASCII.GetBytes(UpgradeRequest()).Concat(frame).ToArray();
            await raw.GetStream().WriteAsync(request);

            Assert.That(await received.Task.WaitAsync(_wait), Is.EqualTo("hi"));
        }

        [Test]
        public async Task Client_FrameSentInSameWriteAsResponse_IsDelivered()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var serverTask = Task.Run(async () =>
                {
                    using var peer = await listener.AcceptTcpClientAsync();
                    var stream = peer.GetStream();
                    var text = new StringBuilder();
                    var buffer = new byte[1024];
                    while (!text.ToString().Contains("\r\n\r\n"))
                    {
                        var n = await stream.ReadAsync(buffer);
                        if (n == 0) return;
                        text.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    }
                    var key = text.ToString().Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))[18..].Trim();
                    var accept = Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    var response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                        $"Sec-WebSocket-Accept: {accept}\r\n\r\n").Concat(new byte[] { 0x81, 0x02, (byte)'h', (byte)'i' }).ToArray();
                    await stream.WriteAsync(response);
                    await Task.Delay(1000);
                });

                using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = port });
                var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.MessageReceived += (_, args) => received.TrySetResult(args.Message);

                await client.ConnectAsync();

                Assert.That(await received.Task.WaitAsync(_wait), Is.EqualTo("hi"));
                await serverTask;
            }
            finally
            {
                listener.Stop();
            }
        }

        [Test]
        public async Task Server_SilentPeer_IsDisconnectedAfterHandshakeTimeout()
        {
            using var server = StartServer(o => o.HandshakeTimeout = TimeSpan.FromMilliseconds(200));
            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);

            var read = await raw.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(TimeSpan.FromSeconds(3));

            Assert.That(read, Is.EqualTo(0));
        }

        [Test]
        public async Task Server_OversizedHeaders_Replies431()
        {
            using var server = StartServer();
            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = raw.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nX-Filler: " + new string('a', 20 * 1024)));

            var buffer = new byte[256];
            var n = await stream.ReadAsync(buffer).AsTask().WaitAsync(_wait);

            Assert.That(Encoding.ASCII.GetString(buffer, 0, n), Does.StartWith("HTTP/1.1 431"));
        }

        [Test]
        public async Task Client_ServerNeverReplies_ThrowsUpgradeExceptionAfterHandshakeTimeout()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _ = listener.AcceptTcpClientAsync();
                using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
                {
                    IPAddress = IPAddress.Loopback,
                    Port = port,
                    HandshakeTimeout = TimeSpan.FromMilliseconds(200),
                });

                Assert.ThrowsAsync<WebSocketUpgradeException>(() => client.ConnectAsync());
                await Task.CompletedTask;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
