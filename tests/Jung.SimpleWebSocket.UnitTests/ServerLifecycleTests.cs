// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.EventArguments;
using Jung.SimpleWebSocket.Wrappers;
using Moq;
using NUnit.Framework;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Tests for the server lifecycle (disposing connections, shutdown, accept loop, connection limit) and for client ids.
    /// </summary>
    [TestFixture]
    public class ServerLifecycleTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);

        #region Helpers

        /// <summary>
        /// A listener that works on a real socket, but remembers every connection it accepted and counts their disposals.
        /// </summary>
        private sealed class TrackingTcpListener : ITcpListener
        {
            private readonly TcpListenerWrapper _inner = new(IPAddress.Loopback, 0);

            public ConcurrentQueue<TrackingTcpClient> Clients { get; } = new();
            public bool IsListening => _inner.IsListening;
            public int LocalPort => _inner.LocalPort;
            public void Start() => _inner.Start();
            public void Stop() => _inner.Stop();
            public void Dispose() => _inner.Dispose();

            public async Task<ITcpClient> AcceptTcpClientAsync(CancellationToken cancellationToken)
            {
                var client = new TrackingTcpClient(await _inner.AcceptTcpClientAsync(cancellationToken));
                Clients.Enqueue(client);
                return client;
            }
        }

        private sealed class TrackingTcpClient(ITcpClient inner) : ITcpClient
        {
            private int _disposeCount;

            public int DisposeCount => Volatile.Read(ref _disposeCount);
            public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
            public INetworkStream GetStream() => inner.GetStream();

            public void Dispose()
            {
                Interlocked.Increment(ref _disposeCount);
                inner.Dispose();
            }
        }

        private static SimpleWebSocketServer StartServer(Action<SimpleWebSocketServerOptions>? configure = null, ITcpListener? listener = null)
        {
            var options = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 };
            configure?.Invoke(options);
            var server = listener == null ? new SimpleWebSocketServer(options) : new SimpleWebSocketServer(options, listener);
            server.Start();
            return server;
        }

        private static SimpleWebSocketClient CreateClient(SimpleWebSocketServer server, string path = "/") =>
            new(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = server.Port, RequestPath = path });

        private static string UpgradeRequest(string path = "/")
        {
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            return $"GET {path} HTTP/1.1\r\nHost: localhost\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
                   $"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\n\r\n";
        }

        private static async Task<string> ReadHeadAsync(NetworkStream stream)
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

        /// <summary>
        /// Opens a raw TCP connection and sends an upgrade request. The connection stays open.
        /// </summary>
        private static async Task<(TcpClient Raw, string Head)> RawUpgradeAsync(SimpleWebSocketServer server, string path = "/")
        {
            var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = raw.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(UpgradeRequest(path)));
            return (raw, await ReadHeadAsync(stream));
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutMilliseconds = 5000)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!condition())
            {
                if (stopwatch.ElapsedMilliseconds > timeoutMilliseconds) Assert.Fail($"Timed out waiting for: {description}");
                await Task.Delay(10);
            }
        }

        private static void UseRequestPathAsClientId(SimpleWebSocketServer server)
        {
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                args.ClientId = args.WebContext.RequestPath.TrimStart('/');
                return Task.CompletedTask;
            };
        }

        #endregion

        #region Disposing connections

        [Test]
        public async Task ClientClosedByServer_TcpClientIsDisposed()
        {
            var listener = new TrackingTcpListener();
            using var server = StartServer(listener: listener);
            var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, args) => connected.TrySetResult(args.ClientId);
            using var client = CreateClient(server);
            await client.ConnectAsync();
            var clientId = await connected.Task.WaitAsync(_wait);
            var tracked = listener.Clients.Single();

            await server.CloseClientConnectionAsync(server.GetClientById(clientId));

            await WaitUntilAsync(() => tracked.DisposeCount >= 1, "the TCP connection of the closed client is disposed");
            Assert.Multiple(() =>
            {
                Assert.That(tracked.DisposeCount, Is.EqualTo(1));
                Assert.That(server.ClientCount, Is.EqualTo(0));
            });
        }

        [Test]
        public async Task Shutdown_DisposesAllClients()
        {
            var listener = new TrackingTcpListener();
            using var server = StartServer(listener: listener);
            var clients = new List<SimpleWebSocketClient>();
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    var client = CreateClient(server);
                    clients.Add(client);
                    await client.ConnectAsync();
                }
                await WaitUntilAsync(() => server.ClientCount == 3, "all clients are registered");

                await server.ShutdownServerAsync();

                await WaitUntilAsync(() => listener.Clients.All(c => c.DisposeCount >= 1), "every connection is disposed");
                Assert.Multiple(() =>
                {
                    Assert.That(listener.Clients, Has.Count.EqualTo(3));
                    Assert.That(listener.Clients.Select(c => c.DisposeCount), Is.All.EqualTo(1));
                    Assert.That(server.ClientCount, Is.EqualTo(0));
                });
            }
            finally
            {
                clients.ForEach(c => c.Dispose());
            }
        }

        [Test]
        public async Task Shutdown_PeerNeverAnswersClose_IsAbortedAfterShutdownTimeoutAndDisposed()
        {
            var listener = new TrackingTcpListener();
            using var server = StartServer(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(300), listener);
            var disconnectedRaised = false;
            server.ClientDisconnected += (_, _) => disconnectedRaised = true;

            // This peer completes the handshake, but never reads again, so it never answers the close frame.
            var (raw, head) = await RawUpgradeAsync(server);
            using var _ = raw;
            Assert.That(head, Does.StartWith("HTTP/1.1 101"));
            await WaitUntilAsync(() => server.ClientCount == 1, "the client is registered");

            var stopwatch = Stopwatch.StartNew();
            await server.ShutdownServerAsync().WaitAsync(_wait);
            stopwatch.Stop();

            await WaitUntilAsync(() => listener.Clients.Single().DisposeCount >= 1, "the connection is disposed");
            Assert.Multiple(() =>
            {
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
                Assert.That(server.ClientCount, Is.EqualTo(0));
                Assert.That(disconnectedRaised, Is.False, "A close that the server started does not raise ClientDisconnected");
            });
        }

        [Test]
        public async Task Shutdown_ManyClientsThatNeverAnswer_TakesAboutOneTimeoutNotOnePerClient()
        {
            using var server = StartServer(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(500));
            var peers = new List<TcpClient>();
            try
            {
                for (var i = 0; i < 6; i++)
                {
                    var (raw, head) = await RawUpgradeAsync(server, $"/peer{i}");
                    peers.Add(raw);
                    Assert.That(head, Does.StartWith("HTTP/1.1 101"));
                }
                await WaitUntilAsync(() => server.ClientCount == 6, "all clients are registered");

                var stopwatch = Stopwatch.StartNew();
                await server.ShutdownServerAsync().WaitAsync(_wait);

                // Closing one after another would take 6 * 500 ms.
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromMilliseconds(2000)));
            }
            finally
            {
                peers.ForEach(p => p.Dispose());
            }
        }

        [Test]
        public async Task FailedHandshake_TcpClientIsDisposed()
        {
            var listener = new TrackingTcpListener();
            using var server = StartServer(listener: listener);
            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            await raw.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"));
            Assert.That(await ReadHeadAsync(raw.GetStream()), Does.StartWith("HTTP/1.1 400"));

            await WaitUntilAsync(() => listener.Clients.Single().DisposeCount >= 1, "the connection of the rejected request is disposed");
        }

        [Test]
        public async Task Shutdown_WhenNeverStarted_DoesNotBlockTheNextShutdown()
        {
            var options = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 };
            using var server = new SimpleWebSocketServer(options);
            await server.ShutdownServerAsync();

            server.Start();
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client = CreateClient(server);
            client.Disconnected += (_, _) => disconnected.TrySetResult();
            await client.ConnectAsync();
            await server.ShutdownServerAsync();

            await disconnected.Task.WaitAsync(_wait);
            Assert.That(server.IsStarted, Is.False);
        }

        [Test]
        public async Task Start_WhenListenerFails_CanBeStartedAgain()
        {
            var failing = new Mock<ITcpListener>();
            failing.Setup(l => l.Start()).Throws(new SocketException((int)SocketError.AddressAlreadyInUse));
            var options = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 };
            using var server = new SimpleWebSocketServer(options, failing.Object);

            Assert.Throws<SocketException>(() => server.Start());
            Assert.That(server.IsStarted, Is.False);

            // The failed listener is dropped, the second start creates a real one.
            server.Start();
            await WaitUntilAsync(() => server.IsListening, "the server is listening");
            Assert.That(server.IsStarted, Is.True);
        }

        #endregion

        #region Accept loop

        [Test]
        public void AcceptErrorDelay_GrowsAndIsCapped()
        {
            Assert.Multiple(() =>
            {
                Assert.That(SimpleWebSocketServer.GetAcceptErrorDelay(1), Is.EqualTo(SimpleWebSocketServer.AcceptErrorBaseDelay));
                Assert.That(SimpleWebSocketServer.GetAcceptErrorDelay(2), Is.EqualTo(SimpleWebSocketServer.AcceptErrorBaseDelay * 2));
                Assert.That(SimpleWebSocketServer.GetAcceptErrorDelay(3), Is.EqualTo(SimpleWebSocketServer.AcceptErrorBaseDelay * 4));
                Assert.That(SimpleWebSocketServer.GetAcceptErrorDelay(10_000), Is.EqualTo(SimpleWebSocketServer.AcceptErrorMaxDelay));
            });
        }

        [Test]
        public async Task AcceptLoop_RepeatedErrors_DoesNotSpin()
        {
            var calls = 0;
            var listener = new Mock<ITcpListener>();
            listener.Setup(l => l.AcceptTcpClientAsync(It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref calls);
                    return Task.FromException<ITcpClient>(new SocketException((int)SocketError.TooManyOpenSockets));
                });
            var options = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 };
            using var server = new SimpleWebSocketServer(options, listener.Object);

            server.Start();
            await Task.Delay(700);
            var callsWhileRunning = Volatile.Read(ref calls);
            await server.ShutdownServerAsync();
            await Task.Delay(300);

            Assert.Multiple(() =>
            {
                // Attempts after about 0, 100, 300 and 700 ms. Without the delay it would be thousands.
                Assert.That(callsWhileRunning, Is.InRange(2, 8));
                Assert.That(Volatile.Read(ref calls), Is.LessThanOrEqualTo(callsWhileRunning + 1), "The loop must stop with the server");
            });
        }

        #endregion

        #region Connection limit

        [Test]
        public void MaxConnections_Negative_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SimpleWebSocketServerOptions().MaxConnections = -1);
        }

        [Test]
        public async Task MaxConnections_ConnectionOverTheLimit_Replies503AndFreedSlotCanBeUsedAgain()
        {
            using var server = StartServer(o => o.MaxConnections = 2);
            using var first = CreateClient(server, "/first");
            using var second = CreateClient(server, "/second");
            await first.ConnectAsync();
            await second.ConnectAsync();
            await WaitUntilAsync(() => server.ClientCount == 2, "both clients are registered");

            var (rejected, head) = await RawUpgradeAsync(server, "/third");
            using (rejected)
            {
                Assert.That(head, Does.StartWith("HTTP/1.1 503 Service Unavailable"));
            }
            Assert.That(server.ClientCount, Is.EqualTo(2), "The connections that were already there are not affected");

            await first.DisconnectAsync();
            await WaitUntilAsync(() => server.ClientCount == 1, "the first client is gone");
            using var fourth = CreateClient(server, "/fourth");
            await fourth.ConnectAsync();

            Assert.That(fourth.IsConnected, Is.True);
        }

        [Test]
        public async Task MaxConnections_CountsConnectionsThatHaveNotFinishedTheHandshake()
        {
            using var server = StartServer(o => o.MaxConnections = 2);
            using var silent1 = new TcpClient();
            using var silent2 = new TcpClient();
            await silent1.ConnectAsync(IPAddress.Loopback, server.Port);
            await silent2.ConnectAsync(IPAddress.Loopback, server.Port);

            var (rejected, head) = await RawUpgradeAsync(server);
            using (rejected)
            {
                Assert.That(head, Does.StartWith("HTTP/1.1 503"));
            }
        }

        [Test]
        public async Task MaxConnections_SlotOfAHandshakeThatTimedOutIsFreed()
        {
            using var server = StartServer(o =>
            {
                o.MaxConnections = 1;
                o.HandshakeTimeout = TimeSpan.FromMilliseconds(300);
            });
            using var silent = new TcpClient();
            await silent.ConnectAsync(IPAddress.Loopback, server.Port);

            var (rejected, head) = await RawUpgradeAsync(server);
            using (rejected)
            {
                Assert.That(head, Does.StartWith("HTTP/1.1 503"));
            }

            // the silent peer is disconnected by the handshake timeout
            Assert.That(await silent.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(_wait), Is.EqualTo(0));
            using var client = CreateClient(server);
            await client.ConnectAsync();
            Assert.That(client.IsConnected, Is.True);
        }

        #endregion

        #region Client ids

        private static (SimpleWebSocketServer Server, WebSocketServerClient First, WebSocketServerClient Second) ServerWithTwoClients()
        {
            var server = new SimpleWebSocketServer(new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 });
            var first = new WebSocketServerClient();
            var second = new WebSocketServerClient();
            Assert.That(server.TryAddClient(first) && server.TryAddClient(second), Is.True);
            return (server, first, second);
        }

        [Test]
        public void ChangeClientId_AnyNonEmptyString_IsAccepted()
        {
            var (server, first, second) = ServerWithTwoClients();
            using var _ = server;
            var oldId = first.Id;

            server.ChangeClientId(first, "alice");

            Assert.Multiple(() =>
            {
                Assert.That(first.Id, Is.EqualTo("alice"));
                Assert.That(server.ActiveClients.ContainsKey(oldId), Is.False);
                Assert.That(server.ActiveClients["alice"], Is.SameAs(first));
                Assert.That(server.ActiveClients[second.Id], Is.SameAs(second));
            });
        }

        [TestCase("")]
        [TestCase("   ")]
        [TestCase(null)]
        public void ChangeClientId_InvalidId_ThrowsAndKeepsTheClient(string? invalid)
        {
            var (server, first, second) = ServerWithTwoClients();
            using var _ = server;
            var oldId = first.Id;

            Assert.That(() => server.ChangeClientId(first, invalid!), Throws.InstanceOf<ArgumentException>());

            Assert.Multiple(() =>
            {
                Assert.That(first.Id, Is.EqualTo(oldId));
                Assert.That(server.ActiveClients[oldId], Is.SameAs(first));
                Assert.That(server.ClientCount, Is.EqualTo(2));
            });
        }

        [Test]
        public void ChangeClientId_DuplicateId_ThrowsAndKeepsBothClients()
        {
            var (server, first, second) = ServerWithTwoClients();
            using var _ = server;
            var firstId = first.Id;
            var secondId = second.Id;

            Assert.That(() => server.ChangeClientId(first, secondId), Throws.TypeOf<ClientIdAlreadyExistsException>());

            Assert.Multiple(() =>
            {
                Assert.That(first.Id, Is.EqualTo(firstId));
                Assert.That(second.Id, Is.EqualTo(secondId));
                Assert.That(server.ActiveClients[firstId], Is.SameAs(first));
                Assert.That(server.ActiveClients[secondId], Is.SameAs(second));
            });
        }

        [Test]
        public void ChangeClientId_SameId_ChangesNothing()
        {
            var (server, first, _) = ServerWithTwoClients();
            using var _s = server;
            var id = first.Id;

            server.ChangeClientId(first, id);

            Assert.Multiple(() =>
            {
                Assert.That(first.Id, Is.EqualTo(id));
                Assert.That(server.ActiveClients[id], Is.SameAs(first));
                Assert.That(server.ClientCount, Is.EqualTo(2));
            });
        }

        [Test]
        public void ChangeClientId_TwoClientsClaimTheSameId_ExactlyOneWinsAndNobodyIsLost()
        {
            for (var i = 0; i < 200; i++)
            {
                var (server, first, second) = ServerWithTwoClients();
                using (server)
                {
                    var results = new ConcurrentBag<bool>();
                    var start = new ManualResetEventSlim();
                    var threads = new[] { first, second }.Select(client => new Thread(() =>
                    {
                        start.Wait();
                        try
                        {
                            server.ChangeClientId(client, "contested");
                            results.Add(true);
                        }
                        catch (ClientIdAlreadyExistsException)
                        {
                            results.Add(false);
                        }
                    })).ToList();
                    threads.ForEach(t => t.Start());
                    start.Set();
                    threads.ForEach(t => t.Join());

                    Assert.Multiple(() =>
                    {
                        Assert.That(results.Count(r => r), Is.EqualTo(1));
                        Assert.That(server.ClientCount, Is.EqualTo(2));
                        Assert.That(server.ActiveClients[first.Id], Is.SameAs(first));
                        Assert.That(server.ActiveClients[second.Id], Is.SameAs(second));
                    });
                }
            }
        }

        [Test]
        public void ClientUpgradeRequestReceivedArgs_ClientId_DefaultsToTheClientIdAndRejectsInvalidValues()
        {
            var client = new WebSocketServerClient();
            var args = new ClientUpgradeRequestReceivedArgs(client, new WebContext(), null);

            Assert.That(args.ClientId, Is.EqualTo(client.Id));
            Assert.That(() => args.ClientId = "", Throws.InstanceOf<ArgumentException>());
            Assert.That(() => args.ClientId = " ", Throws.InstanceOf<ArgumentException>());
            Assert.That(args.ClientId, Is.EqualTo(client.Id), "A rejected value does not change the id");
            args.ClientId = "bob";
            Assert.That(args.ClientId, Is.EqualTo("bob"));
        }

        [Test]
        public async Task IdSetInUpgradeEvent_IsUsed()
        {
            using var server = StartServer();
            UseRequestPathAsClientId(server);
            var connectedId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var messageClientId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, args) => connectedId.TrySetResult(args.ClientId);
            server.MessageReceived += (_, args) => messageClientId.TrySetResult(args.ClientId);
            using var client = CreateClient(server, "/alice");

            await client.ConnectAsync();
            await client.SendTextMessageAsync("hi");

            Assert.Multiple(async () =>
            {
                Assert.That(await connectedId.Task.WaitAsync(_wait), Is.EqualTo("alice"));
                Assert.That(await messageClientId.Task.WaitAsync(_wait), Is.EqualTo("alice"));
                Assert.That(server.ClientIds, Is.EqualTo(new[] { "alice" }));
                Assert.That(server.GetClientById("alice").Id, Is.EqualTo("alice"));
            });
        }

        [Test]
        public async Task DuplicateIdInUpgradeEvent_Replies409AndTheFirstClientStaysConnected()
        {
            using var server = StartServer();
            UseRequestPathAsClientId(server);
            var received = new ConcurrentQueue<string>();
            server.MessageReceived += (_, args) => received.Enqueue($"{args.ClientId}:{args.Message}");
            using var first = CreateClient(server, "/alice");
            await first.ConnectAsync();

            var (rejected, head) = await RawUpgradeAsync(server, "/alice");
            using (rejected)
            {
                Assert.That(head, Does.StartWith("HTTP/1.1 409 Conflict"));
            }
            var secondClient = CreateClient(server, "/alice");
            using (secondClient)
            {
                var exception = Assert.ThrowsAsync<WebSocketUpgradeException>(() => secondClient.ConnectAsync());
                Assert.That(exception!.Message, Does.Contain("already connected"));
            }

            // The rejected attempts must neither remove nor disturb the registered client.
            await first.SendTextMessageAsync("still here");
            await WaitUntilAsync(() => received.Count == 1, "the first client can still send");
            Assert.Multiple(() =>
            {
                Assert.That(first.IsConnected, Is.True);
                Assert.That(server.ClientIds, Is.EqualTo(new[] { "alice" }));
                Assert.That(received, Is.EqualTo(new[] { "alice:still here" }));
            });
        }

        [Test]
        public async Task IdCanBeUsedAgainAfterTheClientDisconnected()
        {
            using var server = StartServer();
            UseRequestPathAsClientId(server);
            using (var first = CreateClient(server, "/alice"))
            {
                await first.ConnectAsync();
                await first.DisconnectAsync();
            }
            await WaitUntilAsync(() => server.ClientCount == 0, "the first client is removed");

            using var second = CreateClient(server, "/alice");
            await second.ConnectAsync();

            Assert.That(server.ClientIds, Is.EqualTo(new[] { "alice" }));
        }

        [Test]
        public async Task SimultaneousRequestsWithTheSameId_ExactlyOneIsUpgraded()
        {
            using var server = StartServer();
            UseRequestPathAsClientId(server);

            var attempts = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => RawUpgradeAsync(server, "/contested")));
            try
            {
                var heads = attempts.Select(a => a.Head).ToList();
                Assert.Multiple(() =>
                {
                    Assert.That(heads.Count(h => h.StartsWith("HTTP/1.1 101")), Is.EqualTo(1));
                    Assert.That(heads.Count(h => h.StartsWith("HTTP/1.1 409")), Is.EqualTo(19));
                    Assert.That(server.ClientIds, Is.EqualTo(new[] { "contested" }));
                });
            }
            finally
            {
                foreach (var attempt in attempts) attempt.Raw.Dispose();
            }
        }

        [Test]
        public void Properties_AreThreadSafe()
        {
            var client = new WebSocketServerClient();

            Parallel.For(0, 1000, i => client.Properties[$"key{i}"] = i);

            Assert.Multiple(() =>
            {
                Assert.That(client.Properties, Is.InstanceOf<ConcurrentDictionary<string, object>>());
                Assert.That(client.Properties, Has.Count.EqualTo(1000));
            });
        }

        #endregion
    }
}
