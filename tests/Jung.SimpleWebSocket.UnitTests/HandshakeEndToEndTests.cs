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

        private static string UpgradeRequestWithHeaders(string extraHeaders) =>
            UpgradeRequest().Replace("\r\n\r\n", "\r\n" + extraHeaders + "\r\n");

        [Test]
        public async Task ServerSendsFromInsideClientConnected_ClientReceivesMessage()
        {
            using var server = StartServer();
            server.ClientConnected += async (_, args) =>
                await server.GetClientById(args.ClientId).SendTextMessageAsync("hello from server");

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

        private static async Task<string> ReadResponseHeadAsync(NetworkStream stream)
        {
            var text = new StringBuilder();
            var buffer = new byte[1024];
            while (!text.ToString().Contains("\r\n\r\n"))
            {
                var n = await stream.ReadAsync(buffer).AsTask().WaitAsync(_wait);
                if (n == 0) break;
                text.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
            return text.ToString();
        }

        private static async Task<string> SendRawAsync(SimpleWebSocketServer server, string request)
        {
            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = raw.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
            return await ReadResponseHeadAsync(stream);
        }

        [Test]
        public async Task Client_RequestPathWithQuery_ServerSeesPathAndQuerySeparately()
        {
            using var server = StartServer();
            var seen = new TaskCompletionSource<(string Path, string Query)>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                seen.TrySetResult((args.WebContext.RequestPath, args.WebContext.Query));
                return Task.CompletedTask;
            };
            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = server.Port,
                RequestPath = "/chat/room?token=abc&user=a%20b",
            });

            await client.ConnectAsync();

            var (path, query) = await seen.Task.WaitAsync(_wait);
            Assert.Multiple(() =>
            {
                Assert.That(client.IsConnected, Is.True);
                Assert.That(path, Is.EqualTo("/chat/room"));
                Assert.That(query, Is.EqualTo("?token=abc&user=a%20b"));
            });
        }

        [Test]
        public async Task Client_RequestPathWithoutLeadingSlash_Connects()
        {
            using var server = StartServer();
            var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                seen.TrySetResult(args.WebContext.RequestTarget);
                return Task.CompletedTask;
            };
            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = server.Port,
                RequestPath = "chat?token=abc",
            });

            await client.ConnectAsync();

            Assert.That(await seen.Task.WaitAsync(_wait), Is.EqualTo("/chat?token=abc"));
        }

        [Test]
        public async Task Server_RequestWithoutUpgradeHeader_Replies400AndRaisesNoUpgradeEvent()
        {
            using var server = StartServer();
            var eventRaised = false;
            server.ClientUpgradeRequestReceivedAsync += (_, _, _) =>
            {
                eventRaised = true;
                return Task.CompletedTask;
            };

            var head = await SendRawAsync(server, "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");

            Assert.Multiple(() =>
            {
                Assert.That(head, Does.StartWith("HTTP/1.1 400 Bad Request"));
                Assert.That(eventRaised, Is.False);
            });
        }

        [Test]
        public async Task Server_RequestWithOnlyConnectionUpgradeHeader_Replies400()
        {
            using var server = StartServer();

            var head = await SendRawAsync(server, "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
                $"Sec-WebSocket-Key: {Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))}\r\n\r\n");

            Assert.That(head, Does.StartWith("HTTP/1.1 400"));
        }

        [TestCase("POST / HTTP/1.1", "Sec-WebSocket-Key: x3JJHMbDL1EzLkh9GBhXDw==")]
        [TestCase("GET / HTTP/1.0", "Sec-WebSocket-Key: x3JJHMbDL1EzLkh9GBhXDw==")]
        [TestCase("GET / HTTP/1.1", "X-Other: 1")]
        [TestCase("GET / HTTP/1.1", "Sec-WebSocket-Key: short")]
        public async Task Server_InvalidUpgradeRequest_Replies400(string requestLine, string keyLine)
        {
            using var server = StartServer();

            var head = await SendRawAsync(server, $"{requestLine}\r\nHost: localhost\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
                $"Sec-WebSocket-Version: 13\r\n{keyLine}\r\n\r\n");

            Assert.That(head, Does.StartWith("HTTP/1.1 400"));
        }

        [Test]
        public async Task Server_SubProtocolSelectedInUpgradeEvent_IsSentToClient()
        {
            using var server = StartServer();
            IReadOnlyList<string>? requested = null;
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                requested = args.RequestedSubProtocols;
                args.SubProtocol = "superchat";
                return Task.CompletedTask;
            };

            var head = await SendRawAsync(server, UpgradeRequestWithHeaders("Sec-WebSocket-Protocol: chat, superchat\r\n"));

            Assert.Multiple(() =>
            {
                Assert.That(head, Does.StartWith("HTTP/1.1 101"));
                Assert.That(head, Does.Contain("Sec-WebSocket-Protocol: superchat\r\n"));
                Assert.That(requested, Is.EqualTo(new[] { "chat", "superchat" }));
            });
        }

        [Test]
        public async Task Server_NoSubProtocolSelected_SendsNoProtocolHeader()
        {
            using var server = StartServer();

            var head = await SendRawAsync(server, UpgradeRequestWithHeaders("Sec-WebSocket-Protocol: chat, superchat\r\n"));

            Assert.Multiple(() =>
            {
                Assert.That(head, Does.StartWith("HTTP/1.1 101"));
                Assert.That(head, Does.Not.Contain("Sec-WebSocket-Protocol"));
            });
        }

        [Test]
        public async Task Server_RejectionWithNonAsciiBody_SendsByteCountAsContentLength()
        {
            using var server = StartServer();
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                args.AcceptRequest = false;
                args.ResponseContext.StatusCode = HttpStatusCode.Forbidden;
                args.ResponseContext.BodyContent = "Zugriff verweigert: äöü€";
                return Task.CompletedTask;
            };

            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = raw.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(UpgradeRequest()));
            using var all = new MemoryStream();
            await stream.CopyToAsync(all).WaitAsync(_wait);

            var text = Encoding.UTF8.GetString(all.ToArray());
            var bodyBytes = all.ToArray().Length - Encoding.UTF8.GetByteCount(text[..(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)]);
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.StartWith("HTTP/1.1 403 Forbidden"));
                Assert.That(text, Does.Contain($"Content-Length: {bodyBytes}\r\n"));
                Assert.That(text, Does.EndWith("Zugriff verweigert: äöü€"));
            });
        }

        [Test]
        public async Task Server_RejectionHeaderWithLineBreak_SendsNoInjectedHeader()
        {
            using var server = StartServer();
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                args.AcceptRequest = false;
                args.ResponseContext.StatusCode = HttpStatusCode.Forbidden;
                args.ResponseContext.Headers.Add("X-Reason", "no\r\nSet-Cookie: injected=1");
                return Task.CompletedTask;
            };

            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = raw.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(UpgradeRequest()));
            using var all = new MemoryStream();
            await stream.CopyToAsync(all).WaitAsync(_wait);

            Assert.That(Encoding.UTF8.GetString(all.ToArray()), Does.Not.Contain("Set-Cookie"));
        }

        [Test]
        public async Task Client_ServerAnswersWith200ButSwitchingProtocolsInReasonPhrase_Throws()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                _ = Task.Run(async () =>
                {
                    using var peer = await listener.AcceptTcpClientAsync();
                    var stream = peer.GetStream();
                    await ReadResponseHeadAsync(stream);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n"));
                    await Task.Delay(500);
                });
                using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = port });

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
