// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Models;
using Moq;
using NUnit.Framework;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Tests for the lifecycle of <see cref="SimpleWebSocketClient"/>: reconnecting, disconnecting and connecting with a timeout.
    /// </summary>
    [TestFixture]
    public class ClientLifecycleTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);

        private static SimpleWebSocketServer StartServer()
        {
            var server = new SimpleWebSocketServer(new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 });
            server.Start();
            return server;
        }

        private static SimpleWebSocketClient CreateClient(int port, Action<SimpleWebSocketClientOptions>? configure = null)
        {
            var options = new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = port };
            configure?.Invoke(options);
            return new SimpleWebSocketClient(options);
        }

        private static Mock<IWebSocket> CreateOpenWebSocket()
        {
            var webSocket = new Mock<IWebSocket>();
            webSocket.SetupGet(w => w.State).Returns(WebSocketState.Open);
            return webSocket;
        }

        #region Reconnect

        [Test]
        public async Task DisconnectAndReconnectImmediately_TenTimes_EveryConnectionWorks()
        {
            using var server = StartServer();
            server.ClientConnected += async (_, args) => await server.GetClientById(args.ClientId).SendTextMessageAsync("welcome");
            using var client = CreateClient(server.Port);
            var disconnects = 0;
            client.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);

            for (var i = 0; i < 10; i++)
            {
                var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnMessage(object? _, Models.EventArguments.MessageReceivedArgs args) => received.TrySetResult(args.Message);
                client.MessageReceived += OnMessage;

                await client.ConnectAsync();

                Assert.That(await received.Task.WaitAsync(_wait), Is.EqualTo("welcome"), $"connection {i}");
                Assert.That(client.IsConnected, Is.True, $"connection {i}");
                client.MessageReceived -= OnMessage;

                await client.DisconnectAsync();
            }

            // The last connection is still usable after all the old receive tasks ended.
            var last = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.MessageReceived += (_, args) => last.TrySetResult(args.Message);
            await client.ConnectAsync();
            Assert.That(await last.Task.WaitAsync(_wait), Is.EqualTo("welcome"));
            Assert.That(client.IsConnected, Is.True);
        }

        [Test]
        public async Task ReconnectFromDisconnectedHandler_TenTimes_NewConnectionIsNotDisposedByOldOne()
        {
            using var server = StartServer();
            var serverClients = new System.Collections.Concurrent.ConcurrentQueue<string>();
            server.ClientConnected += (_, args) => serverClients.Enqueue(args.ClientId);
            using var client = CreateClient(server.Port);

            var reconnected = new SemaphoreSlim(0);
            var reconnects = 0;
            client.Disconnected += async (_, _) =>
            {
                if (Interlocked.Increment(ref reconnects) > 10)
                {
                    return;
                }
                try
                {
                    await client.ConnectAsync();
                }
                finally
                {
                    reconnected.Release();
                }
            };

            await client.ConnectAsync();
            for (var i = 0; i < 10; i++)
            {
                // The server closes the connection, the client reconnects at once from its Disconnected event.
                // ClientConnected is queued after the client is counted, so wait for the one of this connection too.
                await WaitUntilAsync(() => server.ClientCount == 1 && serverClients.Count == i + 1);
                await server.CloseClientConnectionAsync(server.GetClientById(serverClients.Last()));
                Assert.That(await reconnected.WaitAsync(_wait), Is.True, $"reconnect {i}");

                // Give an old receive task the chance to (wrongly) dispose the new connection.
                await Task.Delay(50);
                Assert.That(client.IsConnected, Is.True, $"reconnect {i}");
            }
        }

        [Test]
        public async Task OldReceiveLoopEndsAfterReconnect_NewConnectionSurvives()
        {
            using var server = StartServer();
            server.ClientConnected += async (_, args) =>
            {
                var peer = server.GetClientById(args.ClientId);
                await peer.SendTextMessageAsync("1");
                await peer.SendTextMessageAsync("2");
                await peer.SendTextMessageAsync("3");
            };
            var serverReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, args) => serverReceived.TrySetResult(args.Message);

            // With a queue of one item and a blocked handler, the receive loop of the first connection hangs while it dispatches message 2.
            using var client = CreateClient(server.Port, o => o.EventQueueCapacity = 1);
            using var release = new ManualResetEventSlim();
            var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocked = 0;
            client.MessageReceived += (_, _) =>
            {
                if (Interlocked.Exchange(ref blocked, 1) == 0)
                {
                    handlerEntered.TrySetResult();
                    release.Wait(_wait);
                }
            };
            await client.ConnectAsync();
            await handlerEntered.Task.WaitAsync(_wait);
            await Task.Delay(200); // let the loop read message 2 and wait for a free slot

            // The first connection is closed while its loop is still hanging. Then the client connects again.
            await client.DisconnectAsync().WaitAsync(_wait);
            await client.ConnectAsync().WaitAsync(_wait);
            Assert.That(client.IsConnected, Is.True);

            // The old loop now continues and ends. It must not touch the new connection.
            release.Set();
            await Task.Delay(300);

            Assert.That(client.IsConnected, Is.True, "the old receive loop disposed the new connection");
            await client.SendTextMessageAsync("ping");
            Assert.That(await serverReceived.Task.WaitAsync(_wait), Is.EqualTo("ping"));
        }

        [Test]
        public async Task ConnectAfterFailedConnect_Succeeds()
        {
            using var server = StartServer();
            var freePort = ((IPEndPoint)new Func<EndPoint>(() =>
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var endPoint = probe.LocalEndpoint;
                probe.Stop();
                return endPoint;
            })()).Port;

            // Same client instance first fails and then connects to the real server.
            var options = new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = freePort };
            using var client = new SimpleWebSocketClient(options);
            Assert.That(async () => await client.ConnectAsync(), Throws.TypeOf<WebSocketConnectionException>());
            Assert.That(client.IsConnected, Is.False);

            using var working = CreateClient(server.Port);
            await working.ConnectAsync();
            Assert.That(working.IsConnected, Is.True);
        }

        #endregion

        #region DisconnectAsync

        [Test]
        public async Task DisconnectAsync_CloseThrows_LaterDisconnectIsPossible()
        {
            var webSocket = CreateOpenWebSocket();
            webSocket.Setup(w => w.CloseAsync(It.IsAny<WebSocketCloseStatus>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new WebSocketException("close failed"));
            using var client = CreateClient(1);
            client.UseWebSocket(webSocket.Object);

            Assert.That(async () => await client.DisconnectAsync(), Throws.TypeOf<WebSocketException>());
            Assert.That(async () => await client.DisconnectAsync(), Throws.TypeOf<WebSocketException>());

            // The second call really tried to close again, it was not swallowed by a stuck "disconnecting" flag.
            webSocket.Verify(w => w.CloseAsync(It.IsAny<WebSocketCloseStatus>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            Assert.That(client.DisconnectOrigin, Is.EqualTo(DisconnectOrigin.Unknown), "a failed close is not a local disconnect");
            await Task.CompletedTask;
        }

        [Test]
        public async Task DisconnectAsync_CloseSucceedsAfterEarlierFailure_Closes()
        {
            var webSocket = CreateOpenWebSocket();
            var calls = 0;
            webSocket.Setup(w => w.CloseAsync(It.IsAny<WebSocketCloseStatus>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(() => Interlocked.Increment(ref calls) == 1 ? Task.FromException(new InvalidOperationException("boom")) : Task.CompletedTask);
            using var client = CreateClient(1);
            client.UseWebSocket(webSocket.Object);

            Assert.That(async () => await client.DisconnectAsync(), Throws.TypeOf<WebSocketClientException>());
            await client.DisconnectAsync();

            Assert.That(calls, Is.EqualTo(2));
            Assert.That(client.DisconnectOrigin, Is.EqualTo(DisconnectOrigin.Local));
        }

        [Test]
        public async Task DisconnectAsync_ConcurrentCalls_OnlyOneCloses()
        {
            var webSocket = CreateOpenWebSocket();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            webSocket.Setup(w => w.CloseAsync(It.IsAny<WebSocketCloseStatus>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(() => release.Task);
            using var client = CreateClient(1);
            client.UseWebSocket(webSocket.Object);

            var first = client.DisconnectAsync();
            await client.DisconnectAsync();
            release.SetResult();
            await first;

            webSocket.Verify(w => w.CloseAsync(It.IsAny<WebSocketCloseStatus>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        #endregion

        #region IsConnected

        [Test]
        public void IsConnected_FollowsTheWebSocketState()
        {
            var webSocket = new Mock<IWebSocket>();
            using var client = CreateClient(1);
            Assert.That(client.IsConnected, Is.False, "no WebSocket yet");

            client.UseWebSocket(webSocket.Object);
            foreach (var (state, expected) in new[]
            {
                (WebSocketState.Open, true),
                (WebSocketState.CloseReceived, false),
                (WebSocketState.CloseSent, false),
                (WebSocketState.Closed, false),
                (WebSocketState.Aborted, false),
            })
            {
                webSocket.SetupGet(w => w.State).Returns(state);
                Assert.That(client.IsConnected, Is.EqualTo(expected), state.ToString());
            }
        }

        [Test]
        public async Task IsConnected_ServerClosesConnection_BecomesFalse()
        {
            using var server = StartServer();
            var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, args) => connected.TrySetResult(args.ClientId);
            using var client = CreateClient(server.Port);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += (_, _) => disconnected.TrySetResult();
            await client.ConnectAsync();
            Assert.That(client.IsConnected, Is.True);

            await server.CloseClientConnectionAsync(server.GetClientById(await connected.Task.WaitAsync(_wait)));
            await disconnected.Task.WaitAsync(_wait);

            Assert.That(client.IsConnected, Is.False);
        }

        #endregion

        #region ConnectTimeout

        [Test]
        public void ConnectTimeout_DefaultIsTenSeconds()
        {
            Assert.That(new SimpleWebSocketClientOptions().ConnectTimeout, Is.EqualTo(TimeSpan.FromSeconds(10)));
        }

        [Test]
        public void ConnectAsync_TimeoutElapsed_ThrowsConnectionException()
        {
            // A zero timeout times out at once, before any connect attempt. Without that rule a refused loopback connection (nothing listens
            // on port 1) can fail first on Linux and be reported as a socket error.
            using var client = CreateClient(1, o => o.ConnectTimeout = TimeSpan.Zero);

            var exception = Assert.ThrowsAsync<WebSocketConnectionException>(async () => await client.ConnectAsync());

            Assert.That(exception.Message, Does.Contain("timed out"));
            Assert.That(client.IsConnected, Is.False);
        }

        [Test]
        public void ConnectAsync_CancelledByCaller_IsNotReportedAsTimeout()
        {
            using var client = CreateClient(1);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var exception = Assert.CatchAsync<Exception>(async () => await client.ConnectAsync(cts.Token));

            Assert.That(exception, Is.Not.TypeOf<WebSocketConnectionException>());
        }

        [Test]
        public async Task ConnectAsync_WhileConnecting_Throws()
        {
            // A listener that accepts the TCP connection but never answers keeps the first call in the handshake.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var client = CreateClient(port, o => o.HandshakeTimeout = TimeSpan.FromSeconds(30));
                using var cts = new CancellationTokenSource();
                var first = client.ConnectAsync(cts.Token);
                await WaitUntilAsync(() => listener.Pending());

                Assert.That(async () => await client.ConnectAsync(), Throws.TypeOf<WebSocketClientException>().With.Message.Contains("already connecting"));

                cts.Cancel();
                Assert.CatchAsync<Exception>(async () => await first);
            }
            finally
            {
                listener.Stop();
            }
        }

        #endregion

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + _wait;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail("The condition was not met in time.");
                await Task.Delay(10);
            }
        }
    }
}
