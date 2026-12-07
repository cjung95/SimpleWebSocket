// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.EventArguments;
using Jung.SimpleWebSocket.Wrappers;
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
    /// Tests for the close timeout, the keep-alive dead-peer detection and the origin check.
    /// </summary>
    [TestFixture]
    public class HardeningTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);

        #region Helpers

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

        private static string UpgradeRequest(string extraHeaders = "")
        {
            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            return "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n" +
                   $"Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {key}\r\n{extraHeaders}\r\n";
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
        private static async Task<(TcpClient Raw, string Head)> RawUpgradeAsync(SimpleWebSocketServer server, string extraHeaders = "")
        {
            var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);
            var stream = raw.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(UpgradeRequest(extraHeaders)));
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

        /// <summary>
        /// A server that completes the handshake and then never reads or writes again, so it never answers a close frame or a ping.
        /// </summary>
        private sealed class SilentServer : IAsyncDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task _task;

            public int Port { get; }

            public SilentServer()
            {
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _task = Task.Run(async () =>
                {
                    using var peer = await _listener.AcceptTcpClientAsync();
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
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                        $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
                    await _release.Task;
                });
            }

            public async ValueTask DisposeAsync()
            {
                _release.TrySetResult();
                try { await _task.WaitAsync(_wait); } catch { /* the test is over */ }
                _listener.Stop();
            }
        }

        #endregion

        #region Option validation

        [Test]
        public void Options_HaveSensibleDefaults()
        {
            var options = new SimpleWebSocketServerOptions();

            Assert.Multiple(() =>
            {
                Assert.That(options.CloseTimeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
                Assert.That(options.KeepAliveInterval, Is.EqualTo(TimeSpan.FromSeconds(30)));
                Assert.That(options.KeepAliveTimeout, Is.EqualTo(TimeSpan.FromSeconds(20)));
                Assert.That(options.AllowedOrigins, Is.Empty);
            });
        }

        [Test]
        public void Options_InvalidTimeouts_Throw()
        {
            var options = new SimpleWebSocketClientOptions();

            Assert.Multiple(() =>
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => options.CloseTimeout = TimeSpan.Zero);
                Assert.Throws<ArgumentOutOfRangeException>(() => options.CloseTimeout = TimeSpan.FromSeconds(-2));
                Assert.Throws<ArgumentOutOfRangeException>(() => options.KeepAliveTimeout = TimeSpan.Zero);
                Assert.Throws<ArgumentOutOfRangeException>(() => options.KeepAliveInterval = TimeSpan.FromSeconds(-2));
                Assert.DoesNotThrow(() => options.CloseTimeout = Timeout.InfiniteTimeSpan);
                Assert.DoesNotThrow(() => options.KeepAliveTimeout = Timeout.InfiniteTimeSpan);
                Assert.DoesNotThrow(() => options.KeepAliveInterval = Timeout.InfiniteTimeSpan);
                Assert.DoesNotThrow(() => options.KeepAliveInterval = TimeSpan.Zero);
            });
        }

        #endregion

        #region CloseTimeout

        [Test]
        public async Task CloseClientConnection_PeerNeverAnswersClose_IsAbortedAfterCloseTimeout()
        {
            var listener = new TrackingTcpListener();
            using var server = StartServer(o => o.CloseTimeout = TimeSpan.FromMilliseconds(300), listener);
            var (raw, head) = await RawUpgradeAsync(server);
            using var _ = raw;
            Assert.That(head, Does.StartWith("HTTP/1.1 101"));
            await WaitUntilAsync(() => server.ClientCount == 1, "the client is registered");
            var client = server.ClientIds.Select(server.GetClientById).Single();

            var stopwatch = Stopwatch.StartNew();
            await server.CloseClientConnectionAsync(client).WaitAsync(_wait);
            stopwatch.Stop();

            await WaitUntilAsync(() => listener.Clients.Single().DisposeCount >= 1, "the connection is released after the abort");
            Assert.Multiple(() =>
            {
                Assert.That(stopwatch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250)));
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
                Assert.That(server.ClientCount, Is.EqualTo(0));
            });
        }

        [Test]
        public async Task ClientDisconnect_ServerNeverAnswersClose_ReturnsAfterCloseTimeoutAndDoesNotRaiseDisconnected()
        {
            await using var silent = new SilentServer();
            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = silent.Port,
                CloseTimeout = TimeSpan.FromMilliseconds(300)
            });
            var disconnectedRaised = false;
            client.Disconnected += (_, _) => disconnectedRaised = true;
            await client.ConnectAsync();

            var stopwatch = Stopwatch.StartNew();
            await client.DisconnectAsync().WaitAsync(_wait);
            stopwatch.Stop();

            await WaitUntilAsync(() => !client.IsConnected, "the connection is aborted");
            await Task.Delay(200);
            Assert.Multiple(() =>
            {
                Assert.That(stopwatch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250)));
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
                Assert.That(client.DisconnectOrigin, Is.EqualTo(DisconnectOrigin.Local), "The abort that follows a local close is no new reason");
                Assert.That(disconnectedRaised, Is.False);
            });
        }

        [Test]
        public async Task ClientCanConnectAgainAfterACloseThatTimedOut()
        {
            await using var silent = new SilentServer();
            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = silent.Port,
                CloseTimeout = TimeSpan.FromMilliseconds(200)
            });
            await client.ConnectAsync();
            await client.DisconnectAsync().WaitAsync(_wait);
            await WaitUntilAsync(() => !client.IsConnected, "the connection is aborted");

            // A later disconnect is possible as well
            Assert.DoesNotThrowAsync(() => client.DisconnectAsync().WaitAsync(_wait));
        }

        [Test]
        public async Task SizeLimitViolation_PeerNeverAnswersClose_ConnectionIsAbortedAfterCloseTimeout()
        {
            var listener = new TrackingTcpListener();
            using var server = StartServer(o =>
            {
                o.MaxTextBytes = 10;
                o.CloseTimeout = TimeSpan.FromMilliseconds(300);
            }, listener);
            var disconnected = new TaskCompletionSource<ClientDisconnectedArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientDisconnected += (_, args) => disconnected.TrySetResult(args);

            var (raw, head) = await RawUpgradeAsync(server);
            using var _ = raw;
            Assert.That(head, Does.StartWith("HTTP/1.1 101"));

            // A masked text frame with 50 bytes of payload (mask key 0, so the payload is sent as is). The peer never reads the close frame.
            var frame = new byte[] { 0x81, 0x80 | 50, 0, 0, 0, 0 }.Concat(Enumerable.Repeat((byte)'a', 50)).ToArray();
            await raw.GetStream().WriteAsync(frame);

            var args = await disconnected.Task.WaitAsync(_wait);
            await WaitUntilAsync(() => listener.Clients.Single().DisposeCount >= 1, "the connection is released after the abort");
            Assert.Multiple(() =>
            {
                Assert.That(args.Client.DisconnectOrigin, Is.EqualTo(DisconnectOrigin.ApplicationError));
                Assert.That(args.ClosingStatusDescription, Is.EqualTo("Text message too large"));
                Assert.That(server.ClientCount, Is.EqualTo(0));
            });
        }

        #endregion

        #region Keep-alive

        [Test]
        public async Task KeepAlive_PeerStopsAnsweringPings_IsDisconnected()
        {
            var listener = new TrackingTcpListener();
            using var server = StartServer(o =>
            {
                o.KeepAliveInterval = TimeSpan.FromMilliseconds(200);
                o.KeepAliveTimeout = TimeSpan.FromMilliseconds(300);
            }, listener);
            var disconnected = new TaskCompletionSource<ClientDisconnectedArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientDisconnected += (_, args) => disconnected.TrySetResult(args);

            // This peer completes the handshake, but never reads again, so it never answers a ping.
            var (raw, head) = await RawUpgradeAsync(server);
            using var _ = raw;
            Assert.That(head, Does.StartWith("HTTP/1.1 101"));

            var args = await disconnected.Task.WaitAsync(_wait);
            await WaitUntilAsync(() => listener.Clients.Single().DisposeCount >= 1, "the connection is released");
            Assert.Multiple(() =>
            {
                Assert.That(args.Client.DisconnectOrigin, Is.EqualTo(DisconnectOrigin.Remote));
                Assert.That(args.ClosingStatusDescription, Is.Not.Empty, "The reason of the abort is passed on");
                Assert.That(server.ClientCount, Is.EqualTo(0));
            });
        }

        [Test]
        public async Task KeepAlive_ClientDetectsAServerThatStopsAnsweringPings()
        {
            await using var silent = new SilentServer();
            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = silent.Port,
                KeepAliveInterval = TimeSpan.FromMilliseconds(200),
                KeepAliveTimeout = TimeSpan.FromMilliseconds(300)
            });
            var disconnected = new TaskCompletionSource<DisconnectedArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += (_, args) => disconnected.TrySetResult(args);
            await client.ConnectAsync();

            await disconnected.Task.WaitAsync(_wait);

            Assert.Multiple(() =>
            {
                Assert.That(client.IsConnected, Is.False);
                Assert.That(client.DisconnectOrigin, Is.EqualTo(DisconnectOrigin.Remote));
            });
        }

        [Test]
        public async Task KeepAlive_HealthyIdleConnection_StaysOpen()
        {
            using var server = StartServer(o =>
            {
                o.KeepAliveInterval = TimeSpan.FromMilliseconds(100);
                o.KeepAliveTimeout = TimeSpan.FromMilliseconds(400);
            });
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, args) => received.TrySetResult(args.Message);
            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = server.Port,
                KeepAliveInterval = TimeSpan.FromMilliseconds(100),
                KeepAliveTimeout = TimeSpan.FromMilliseconds(400)
            });
            var clientDisconnected = false;
            client.Disconnected += (_, _) => clientDisconnected = true;
            await client.ConnectAsync();

            await Task.Delay(1500);
            await client.SendTextMessageAsync("still there");

            Assert.Multiple(() =>
            {
                Assert.That(client.IsConnected, Is.True);
                Assert.That(clientDisconnected, Is.False);
            });
            Assert.That(await received.Task.WaitAsync(_wait), Is.EqualTo("still there"));
        }

        #endregion

        #region AllowedOrigins

        [TestCase("https://app.example.com", "https://app.example.com", true)]
        [TestCase("https://APP.example.com", "https://app.example.com", true)]
        [TestCase("https://app.example.com/", "https://app.example.com", true)]
        [TestCase("https://app.example.com", "https://app.example.com/", true)]
        [TestCase("https://evil.example.com", "https://app.example.com", false)]
        [TestCase("http://app.example.com", "https://app.example.com", false)]
        [TestCase("https://app.example.com:8443", "https://app.example.com", false)]
        [TestCase("null", "https://app.example.com", false)]
        public async Task AllowedOrigins_Origin_IsCheckedInTheHandshake(string origin, string allowed, bool expectUpgrade)
        {
            using var server = StartServer(o => o.AllowedOrigins = [allowed]);
            var upgradeEventRaised = false;
            server.ClientUpgradeRequestReceivedAsync += (_, _, _) =>
            {
                upgradeEventRaised = true;
                return Task.CompletedTask;
            };

            var (raw, head) = await RawUpgradeAsync(server, $"Origin: {origin}\r\n");
            using var _ = raw;

            Assert.Multiple(() =>
            {
                Assert.That(head, Does.StartWith(expectUpgrade ? "HTTP/1.1 101" : "HTTP/1.1 403"));
                Assert.That(upgradeEventRaised, Is.EqualTo(expectUpgrade));
            });
            if (!expectUpgrade)
            {
                await WaitUntilAsync(() => server.ClientCount == 0, "no client is registered");
            }
        }

        [Test]
        public async Task AllowedOrigins_SeveralEntries_AnyMatchIsAllowed()
        {
            using var server = StartServer(o => o.AllowedOrigins = ["https://one.example.com", "https://two.example.com"]);

            var (raw, head) = await RawUpgradeAsync(server, "Origin: https://two.example.com\r\n");
            using var _ = raw;

            Assert.That(head, Does.StartWith("HTTP/1.1 101"));
        }

        [Test]
        public async Task AllowedOrigins_NoOriginHeader_IsAllowed()
        {
            using var server = StartServer(o => o.AllowedOrigins = ["https://app.example.com"]);

            var (raw, head) = await RawUpgradeAsync(server);
            using var _ = raw;

            Assert.That(head, Does.StartWith("HTTP/1.1 101"));
        }

        [Test]
        public async Task AllowedOrigins_Empty_AllowsEveryOrigin()
        {
            using var server = StartServer();

            var (raw, head) = await RawUpgradeAsync(server, "Origin: https://anything.example.com\r\n");
            using var _ = raw;

            Assert.That(head, Does.StartWith("HTTP/1.1 101"));
        }

        [Test]
        public async Task AllowedOrigins_RejectedOrigin_DoesNotBlockLaterAllowedClients()
        {
            using var server = StartServer(o => o.AllowedOrigins = ["https://app.example.com"]);

            var (rejected, rejectedHead) = await RawUpgradeAsync(server, "Origin: https://evil.example.com\r\n");
            using var _ = rejected;
            var (accepted, acceptedHead) = await RawUpgradeAsync(server, "Origin: https://app.example.com\r\n");
            using var __ = accepted;

            Assert.Multiple(() =>
            {
                Assert.That(rejectedHead, Does.StartWith("HTTP/1.1 403"));
                Assert.That(acceptedHead, Does.StartWith("HTTP/1.1 101"));
            });
        }

        #endregion
    }
}
