// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Jung.SimpleWebSocket.Models;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Cross-checks against other implementations over ws:// and wss://:
    /// <see cref="ClientWebSocket"/> against our server, and our client against a Kestrel (ASP.NET Core) WebSocket server.
    /// </summary>
    [TestFixture]
    public class InteropTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);
        private X509Certificate2 _certificate = null!;

        [OneTimeSetUp]
        public void CreateCertificate() => _certificate = TestCertificates.Create();

        [OneTimeTearDown]
        public void DisposeCertificate() => _certificate.Dispose();

        #region ClientWebSocket -> our server

        private SimpleWebSocketServer StartOurServer(bool useTls)
        {
            var options = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 };
            if (useTls)
            {
                options.Tls = new SslServerAuthenticationOptions { ServerCertificate = _certificate };
            }

            var server = new SimpleWebSocketServer(options);
            server.MessageReceived += async (_, args) =>
            {
                try { await server.GetClientById(args.ClientId).SendTextMessageAsync("echo:" + args.Message); } catch (Exception) { }
            };
            server.BinaryMessageReceived += async (_, args) =>
            {
                try { await server.GetClientById(args.ClientId).SendBinaryDataAsync(args.Message); } catch (Exception) { }
            };
            server.Start();
            return server;
        }

        private ClientWebSocket CreateClientWebSocket(bool useTls)
        {
            var client = new ClientWebSocket();
            if (useTls)
            {
                var thumbprint = _certificate.Thumbprint;
                client.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate != null && new X509Certificate2(certificate).Thumbprint == thumbprint;
            }
            return client;
        }

        private static Uri ServerUri(bool useTls, int port, string path = "/")
            => new($"{(useTls ? "wss" : "ws")}://127.0.0.1:{port}{path}");

        private static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveMessageAsync(WebSocket socket)
        {
            using var cts = new CancellationTokenSource(_wait);
            using var stream = new MemoryStream();
            var buffer = new byte[8192];
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, cts.Token);
                stream.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);
            return (result.MessageType, stream.ToArray());
        }

        [Test]
        public async Task ClientWebSocket_ToOurServer_TextBinaryAndLargeMessages([Values(false, true)] bool useTls)
        {
            await using var server = StartOurServer(useTls);
            using var client = CreateClientWebSocket(useTls);
            await client.ConnectAsync(ServerUri(useTls, server.Port), CancellationToken.None);

            await client.SendAsync(Encoding.UTF8.GetBytes("hello ünïcödé €"), WebSocketMessageType.Text, true, CancellationToken.None);
            var (textType, textData) = await ReceiveMessageAsync(client);
            Assert.That(textType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(Encoding.UTF8.GetString(textData), Is.EqualTo("echo:hello ünïcödé €"));

            var binary = new byte[300_000];
            new Random(1).NextBytes(binary);
            await client.SendAsync(binary, WebSocketMessageType.Binary, true, CancellationToken.None);
            var (binaryType, binaryData) = await ReceiveMessageAsync(client);
            Assert.That(binaryType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(binaryData, Is.EqualTo(binary));

            // A message sent in several frames
            var fragmented = Encoding.UTF8.GetBytes(new string('x', 20_000));
            await client.SendAsync(fragmented.AsMemory(0, 7000), WebSocketMessageType.Text, false, CancellationToken.None);
            await client.SendAsync(fragmented.AsMemory(7000, 7000), WebSocketMessageType.Text, false, CancellationToken.None);
            await client.SendAsync(fragmented.AsMemory(14000), WebSocketMessageType.Text, true, CancellationToken.None);
            var (_, fragmentedData) = await ReceiveMessageAsync(client);
            Assert.That(Encoding.UTF8.GetString(fragmentedData), Is.EqualTo("echo:" + new string('x', 20_000)));
        }

        [Test]
        public async Task ClientWebSocket_ClosesFirst_ServerSeesRemoteDisconnect([Values(false, true)] bool useTls)
        {
            await using var server = StartOurServer(useTls);
            var disconnected = new TaskCompletionSource<ClientDisconnectedArgsSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientDisconnected += (_, args) => disconnected.TrySetResult(new(args.ClosingStatusDescription));

            using var client = CreateClientWebSocket(useTls);
            await client.ConnectAsync(ServerUri(useTls, server.Port), CancellationToken.None);
            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);

            Assert.That(client.State, Is.EqualTo(WebSocketState.Closed));
            Assert.That((await disconnected.Task.WaitAsync(_wait)).Description, Is.EqualTo("bye"));
            Assert.That(server.ActiveClients, Is.Empty);
        }

        [Test]
        public async Task ClientWebSocket_ServerClosesFirst_ClientReceivesCloseFrame([Values(false, true)] bool useTls)
        {
            await using var server = StartOurServer(useTls);
            var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, args) => connected.TrySetResult(args.ClientId);

            using var client = CreateClientWebSocket(useTls);
            await client.ConnectAsync(ServerUri(useTls, server.Port), CancellationToken.None);
            var id = await connected.Task.WaitAsync(_wait);

            await server.CloseClientConnectionAsync(server.GetClientById(id), WebSocketCloseStatus.NormalClosure, "server says bye");
            using var cts = new CancellationTokenSource(_wait);
            var result = await client.ReceiveAsync(new byte[16], cts.Token);

            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Close));
            Assert.That(result.CloseStatusDescription, Is.EqualTo("server says bye"));
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
        }

        [Test]
        public async Task ClientWebSocket_SubProtocolNegotiation_ServerPicksOne()
        {
            await using var server = StartOurServer(useTls: false);
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                args.SubProtocol = args.RequestedSubProtocols.Contains("chat.v2") ? "chat.v2" : null;
                return Task.CompletedTask;
            };

            using var client = new ClientWebSocket();
            client.Options.AddSubProtocol("chat.v1");
            client.Options.AddSubProtocol("chat.v2");
            await client.ConnectAsync(ServerUri(false, server.Port), CancellationToken.None);

            Assert.That(client.SubProtocol, Is.EqualTo("chat.v2"));
        }

        [Test]
        public async Task ClientWebSocket_PathAndQuery_AreSeenByServer()
        {
            await using var server = StartOurServer(useTls: false);
            var seen = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                seen.TrySetResult((args.WebContext.RequestPath, args.WebContext.Query));
                return Task.CompletedTask;
            };

            using var client = new ClientWebSocket();
            await client.ConnectAsync(ServerUri(false, server.Port, "/a/b?token=a%20b&x=1"), CancellationToken.None);

            var (path, query) = await seen.Task.WaitAsync(_wait);
            Assert.That(path, Is.EqualTo("/a/b"));
            Assert.That(query, Does.Contain("token=a%20b"));
        }

        private sealed record ClientDisconnectedArgsSnapshot(string? Description);

        #endregion

        #region Our client -> Kestrel

        private async Task<(WebApplication App, int Port)> StartKestrelAsync(bool useTls)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                if (useTls)
                {
                    kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(_certificate));
                }
                else
                {
                    kestrel.Listen(IPAddress.Loopback, 0);
                }
            });

            var app = builder.Build();
            app.UseWebSockets();
            app.Map("/echo", async (HttpContext context) =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    return;
                }

                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var buffer = new byte[4096];
                try
                {
                    while (socket.State == WebSocketState.Open)
                    {
                        using var message = new MemoryStream();
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                            message.Write(buffer, 0, result.Count);
                        }
                        while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, result.CloseStatusDescription, CancellationToken.None);
                            break;
                        }

                        await socket.SendAsync(message.ToArray(), result.MessageType, true, context.RequestAborted);
                    }
                }
                catch (Exception)
                {
                    // The test ends the connection in different ways
                }
            });
            app.Map("/greet-and-close", async (HttpContext context) =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.SendAsync(Encoding.UTF8.GetBytes("greeting"), WebSocketMessageType.Text, true, CancellationToken.None);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "kestrel bye", CancellationToken.None);
            });

            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return (app, new Uri(address).Port);
        }

        private SimpleWebSocketClient CreateOurClient(bool useTls, int port, string path)
        {
            var thumbprint = _certificate.Thumbprint;
            return new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = port,
                RequestPath = path,
                Tls = useTls
                    ? new SslClientAuthenticationOptions
                    {
                        TargetHost = "localhost",
                        RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate != null && new X509Certificate2(certificate).Thumbprint == thumbprint
                    }
                    : null
            });
        }

        [Test]
        public async Task OurClient_ToKestrel_TextBinaryAndLargeMessages([Values(false, true)] bool useTls)
        {
            var (app, port) = await StartKestrelAsync(useTls);
            await using var _ = new AsyncDisposer(app);
            await using var client = CreateOurClient(useTls, port, "/echo");
            var texts = new System.Collections.Concurrent.BlockingCollection<string>();
            var binaries = new System.Collections.Concurrent.BlockingCollection<byte[]>();
            client.MessageReceived += (_, args) => texts.Add(args.Message);
            client.BinaryMessageReceived += (_, args) => binaries.Add(args.Message);
            await client.ConnectAsync();

            await client.SendTextMessageAsync("hello ünïcödé €");
            Assert.That(texts.TryTake(out var text, _wait), Is.True);
            Assert.That(text, Is.EqualTo("hello ünïcödé €"));

            var largeText = new string('ä', 200_000);
            await client.SendTextMessageAsync(largeText);
            Assert.That(texts.TryTake(out var largeEcho, _wait), Is.True);
            Assert.That(largeEcho, Is.EqualTo(largeText));

            var binary = new byte[500_000];
            new Random(2).NextBytes(binary);
            await client.SendBinaryDataAsync(binary);
            Assert.That(binaries.TryTake(out var binaryEcho, _wait), Is.True);
            Assert.That(binaryEcho, Is.EqualTo(binary));

            await client.DisconnectAsync();
        }

        [Test]
        public async Task OurClient_ToKestrel_LocalCloseCompletesAndIsQuick([Values(false, true)] bool useTls)
        {
            var (app, port) = await StartKestrelAsync(useTls);
            await using var _ = new AsyncDisposer(app);
            await using var client = CreateOurClient(useTls, port, "/echo");
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += (_, _) => disconnected.TrySetResult();
            await client.ConnectAsync();

            var started = DateTime.UtcNow;
            await client.DisconnectAsync();

            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(2)));
            Assert.That(client.IsConnected, Is.False);
        }

        [Test]
        public async Task OurClient_ToKestrel_ServerCloses_ClientRaisesDisconnectedWithDescription([Values(false, true)] bool useTls)
        {
            var (app, port) = await StartKestrelAsync(useTls);
            await using var _ = new AsyncDisposer(app);
            await using var client = CreateOurClient(useTls, port, "/greet-and-close");
            var greeting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.MessageReceived += (_, args) => greeting.TrySetResult(args.Message);
            client.Disconnected += (_, args) => disconnected.TrySetResult(args.ClosingStatusDescription);
            await client.ConnectAsync();

            Assert.That(await greeting.Task.WaitAsync(_wait), Is.EqualTo("greeting"));
            Assert.That(await disconnected.Task.WaitAsync(_wait), Is.EqualTo("kestrel bye"));
        }

        [Test]
        public async Task OurClient_ToKestrel_RequestWithoutWebSocketPath_IsRefused()
        {
            var (app, port) = await StartKestrelAsync(useTls: false);
            await using var _ = new AsyncDisposer(app);
            await using var client = CreateOurClient(useTls: false, port, "/does-not-exist");

            Assert.ThrowsAsync<Exceptions.WebSocketUpgradeException>(() => client.ConnectAsync());
        }

        private sealed class AsyncDisposer(WebApplication app) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }

        #endregion
    }
}
