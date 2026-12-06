// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Helpers;
using Jung.SimpleWebSocket.Models;
using Moq;
using NUnit.Framework;
using System.Text;

// internals of the simple web socket project are visible to the test project
// because of the InternalsVisibleTo attribute in the AssemblyInfo.cs

namespace Jung.SimpleWebSocket.UnitTests
{
    public class WebSocketUpgradeHandlerTests
    {
        private readonly Mock<INetworkStream> _mockNetworkStream;
        private readonly Mock<WebSocketHelper> _mockWebSocketHelper;
        private readonly WebSocketUpgradeHandler _socketWrapper;


        public WebSocketUpgradeHandlerTests()
        {
            _mockNetworkStream = new Mock<INetworkStream>();
            _mockWebSocketHelper = new Mock<WebSocketHelper>();
            _socketWrapper = new WebSocketUpgradeHandler(_mockNetworkStream.Object, _mockWebSocketHelper.Object);
        }

        [Test]
        public async Task AwaitContextAsync_ShouldReturnWebContext()
        {
            // Arrange
            var cancellationToken = new CancellationToken();
            var requestString = "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n";
            var requestBytes = Encoding.ASCII.GetBytes(requestString);
            var sequence = new MockSequence();
            _mockNetworkStream.InSequence(sequence).Setup(ns => ns.ReadAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(requestBytes.Length).Callback<byte[], CancellationToken>((buffer, ct) => requestBytes.CopyTo(buffer, 0));
            _mockNetworkStream.InSequence(sequence).Setup(ns => ns.ReadAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);

            // Act
            var context = await _socketWrapper.AwaitContextAsync(16 * 1024, cancellationToken);

            // Assert
            Assert.That(context, Is.Not.Null);
            Assert.That(context.HostName, Is.EqualTo("localhost"));
        }

        [TestCase("localhost", 8010, "/")]
        [TestCase("ws://192.168.123.123/", 8010, "/chat")]
        [TestCase("wss://10.10.184.12", 8010, "/")]
        public async Task AcceptWebSocketAsync_ShouldSendUpgradeResponse(string hostname, int port, string path)
        {
            // Arrange
            var cancellationToken = new CancellationToken();
            var request = new WebContext(
                $"GET {path} HTTP/1.1\n\r" +
                $"Host: {hostname}:{port}\n\r" +
                $"Connection: upgrade\n\r" +
                $"Upgrade: websocket\n\r" +
                $"Sec-WebSocket-Version: 13\n\r" +
                $"Sec-WebSocket-Key: {Convert.ToBase64String(Guid.NewGuid().ToByteArray())}\n\r\n\r");

            var response = string.Empty;
            _mockNetworkStream.Setup(ns => ns.WriteAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).Callback<byte[], CancellationToken>((buffer, ct) => { response = Encoding.UTF8.GetString(buffer); });

            // Act
            await _socketWrapper.AcceptWebSocketAsync(request, new WebContext(), null, cancellationToken);

            // Assert
            Assert.That(response, Does.Contain("HTTP/1.1 101 Switching Protocols"));
        }

        [TestCase("foo, bar", "foo")]
        [TestCase("foo, bar", "bar")]
        [TestCase("foo, bar")]
        public async Task AcceptWebSocketAsync_ShouldSendUpgradeResponseWithCorrectProtocol(string protocolHeaderValue = "", string? serverSubprotocol = null)
        {
            // Arrange
            var cancellationToken = new CancellationToken();
            var request = new WebContext(
                $"GET / HTTP/1.1\n\r" +
                $"Host: localhost\n\r" +
                $"Connection: upgrade\n\r" +
                $"Upgrade: websocket\n\r" +
                $"Sec-WebSocket-Version: 13\n\r" +
                $"Sec-WebSocket-Key: {Convert.ToBase64String(Guid.NewGuid().ToByteArray())}\n\r" +
                $"Sec-WebSocket-Protocol: {protocolHeaderValue}\n\r\n\r");

            var response = string.Empty;
            _mockNetworkStream.Setup(ns => ns.WriteAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).Callback<byte[], CancellationToken>((buffer, ct) => { response = Encoding.UTF8.GetString(buffer); });

            // Act
            await _socketWrapper.AcceptWebSocketAsync(request, new WebContext(), serverSubprotocol, cancellationToken);

            // Assert
            Assert.Multiple(() =>
            {
                Assert.That(response, Does.Contain("HTTP/1.1 101 Switching Protocols"));
                if (serverSubprotocol != null)
                {
                    Assert.That(response, Does.Contain($"Sec-WebSocket-Protocol: {serverSubprotocol}"));
                }
            });
        }

        [Test]
        public async Task SendUpgradeRequestAsync_ShouldSendRequestHeaders()
        {
            // Arrange
            var cancellationToken = new CancellationToken();
            var requestContext = WebContext.CreateRequest(hostName: "localhost", port: 80, requestPath: "/");
            var response = string.Empty;
            _mockNetworkStream.Setup(ns => ns.WriteAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).Callback<byte[], CancellationToken>((buffer, ct) => { response = Encoding.UTF8.GetString(buffer); });


            // Act
            await _socketWrapper.SendUpgradeRequestAsync(requestContext, cancellationToken);

            // Assert
            Assert.That(response, Does.Contain("GET / HTTP/1.1"));
        }

        [Test]
        public void ValidateUpgradeResponse_ShouldThrowException_WhenStatusLineIsInvalid()
        {
            // Arrange
            var responseContext = new WebContext("HTTP/1.1 200 OK\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: dummy\r\n\r\n");
            var requestContext = WebContext.CreateRequest("localhost", 80, "/");

            // Act & Assert
            var ex = Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ValidateUpgradeResponse(responseContext, requestContext));
            Assert.That(ex.Message, Is.EqualTo("Invalid status code, expected '101 Switching Protocols'."));
        }

        [Test]
        public void ValidateUpgradeResponse_ShouldThrowException_WhenHeadersAreInvalid()
        {
            // Arrange
            var responseContext = new WebContext("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: dummy\r\n\r\n");
            var requestContext = WebContext.CreateRequest("localhost", 80, "/");

            // Act & Assert
            var ex = Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ValidateUpgradeResponse(responseContext, requestContext));
            Assert.That(ex.Message, Is.EqualTo("Invalid 'Upgrade' or 'Connection' header."));
        }

        [Test]
        public void ValidateUpgradeResponse_ShouldThrowException_WhenSecWebSocketAcceptIsMissing()
        {
            // Arrange
            var responseContext = new WebContext("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\r\n");
            var requestContext = WebContext.CreateRequest("localhost", 80, "/");

            // Act & Assert
            var ex = Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ValidateUpgradeResponse(responseContext, requestContext));
            Assert.That(ex.Message, Is.EqualTo("Missing 'Sec-WebSocket-Accept' header."));
        }

        [Test]
        public void ValidateUpgradeResponse_ShouldThrowException_WhenSecWebSocketAcceptIsInvalid()
        {
            // Arrange
            var responseContext = new WebContext("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: invalid\r\n\r\n");
            var requestContext = WebContext.CreateRequest("localhost", 80, "/");
            requestContext.Headers.Add("Sec-WebSocket-Key", "dummy");

            // Act & Assert
            var ex = Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ValidateUpgradeResponse(responseContext, requestContext));
            Assert.That(ex.Message, Is.EqualTo("Invalid 'Sec-WebSocket-Accept' value."));
        }

        [Test]
        public void ProcessWebSocketProtocolHeader_ShouldReturnServerProtocol()
        {
            // Arrange 
            var clientProtocol = "foo, bar";
            var serverProtocol = "foo";

            // Act
            WebSocketUpgradeHandler.ProcessWebSocketProtocolHeader(clientProtocol, serverProtocol, out var acceptProtocol);
            // Assert
            Assert.That(acceptProtocol, Is.EqualTo("foo"));
        }

        [Test]
        public void ProcessWebSocketProtocolHeader_ShouldThrow_WhenServerProtocolIsEmpty()
        {
            // Arrange 
            var protocol = "foo";

            // Act & Assert
            var ex = Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ProcessWebSocketProtocolHeader(null, protocol, out _));
            Assert.That(ex.Message, Does.Contain("The WebSocket client did not request any protocols, but"));

        }

        [Test]
        public void ProcessWebSocketProtocolHeader_ShouldThrow_WhenClientProtocolIsEmpty()
        {
            // Arrange 
            var protocol = "foo, bar";

            // Act & Assert
            WebSocketUpgradeHandler.ProcessWebSocketProtocolHeader(protocol, null, out var acceptProtocol);
            Assert.That(acceptProtocol, Is.EqualTo(string.Empty));
        }

        private void SetupChunkedReads(byte[] data, int chunkSize)
        {
            var source = new MemoryStream(data);
            _mockNetworkStream
                .Setup(ns => ns.ReadAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
                .Returns<byte[], CancellationToken>((buffer, ct) =>
                    new ValueTask<int>(source.Read(buffer, 0, Math.Min(chunkSize, buffer.Length))));
        }

        [Test]
        public async Task AwaitContextAsync_HeadersSplitByteByByte_ShouldParse()
        {
            SetupChunkedReads(Encoding.ASCII.GetBytes("GET /chat HTTP/1.1\r\nHost: localhost:1234\r\n\r\n"), 1);

            var context = await _socketWrapper.AwaitContextAsync(16 * 1024, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(context.HostName, Is.EqualTo("localhost"));
                Assert.That(context.Port, Is.EqualTo(1234));
                Assert.That(context.RequestPath, Is.EqualTo("/chat"));
            });
        }

        [Test]
        public async Task AwaitContextAsync_FrameInSameRead_ShouldBeDeliveredToWebSocketStream()
        {
            byte[] frame = [0x81, 0x02, (byte)'h', (byte)'i'];
            var data = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n").Concat(frame).ToArray();
            SetupChunkedReads(data, 1024);
            Stream? captured = null;
            var innerStream = new MemoryStream([0x99]);
            _mockNetworkStream.SetupGet(ns => ns.Stream).Returns(innerStream);
            _mockWebSocketHelper
                .Setup(h => h.CreateFromStream(It.IsAny<Stream>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<TimeSpan>()))
                .Callback<Stream, bool, string?, TimeSpan>((stream, _, _, _) => captured = stream)
                .Returns(new Mock<IWebSocket>().Object);

            await _socketWrapper.AwaitContextAsync(16 * 1024, CancellationToken.None);
            _socketWrapper.CreateWebSocket(isServer: true);

            var buffer = new byte[16];
            var total = 0;
            int read;
            while ((read = await captured!.ReadAsync(buffer.AsMemory(total))) > 0) total += read;
            Assert.That(buffer[..total], Is.EqualTo(frame.Append((byte)0x99).ToArray()));
        }

        [Test]
        public async Task AwaitContextAsync_HeadersExactlyAtLimit_ShouldSucceed()
        {
            var request = "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n";
            SetupChunkedReads(Encoding.ASCII.GetBytes(request), 7);

            var context = await _socketWrapper.AwaitContextAsync(request.Length, CancellationToken.None);

            Assert.That(context.HostName, Is.EqualTo("localhost"));
        }

        [Test]
        public void AwaitContextAsync_HeadersOverLimit_ShouldThrowHeaderTooLarge()
        {
            var request = "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n";
            SetupChunkedReads(Encoding.ASCII.GetBytes(request), 7);

            Assert.ThrowsAsync<HandshakeHeaderTooLargeException>(() => _socketWrapper.AwaitContextAsync(request.Length - 1, CancellationToken.None));
        }

        [Test]
        public void AwaitContextAsync_NoTerminatorOverLimit_ShouldThrowHeaderTooLarge()
        {
            SetupChunkedReads(Encoding.ASCII.GetBytes(new string('a', 5000)), 1024);

            Assert.ThrowsAsync<HandshakeHeaderTooLargeException>(() => _socketWrapper.AwaitContextAsync(2048, CancellationToken.None));
        }

        [Test]
        public void AwaitContextAsync_PeerNeverSends_ShouldBeCancelledByTimeout()
        {
            _mockNetworkStream
                .Setup(ns => ns.ReadAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
                .Returns<byte[], CancellationToken>(async (_, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                });

            Assert.ThrowsAsync<WebSocketUpgradeException>(() =>
                WebSocketUpgradeHandler.RunWithHandshakeTimeoutAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None,
                    ct => _socketWrapper.AwaitContextAsync(16 * 1024, ct)));
        }

        [Test]
        public void RunWithHandshakeTimeoutAsync_CallerCancels_ShouldKeepCancellation()
        {
            using var cts = new CancellationTokenSource(50);
            Assert.CatchAsync<OperationCanceledException>(() =>
                WebSocketUpgradeHandler.RunWithHandshakeTimeoutAsync(TimeSpan.FromSeconds(30), cts.Token,
                    ct => Task.Delay(Timeout.Infinite, ct)));
        }

        [Test]
        public void AwaitContextAsync_EarlyEof_ShouldThrowUpgradeException()
        {
            SetupChunkedReads(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHo"), 1024);

            var ex = Assert.ThrowsAsync<WebSocketUpgradeException>(() => _socketWrapper.AwaitContextAsync(16 * 1024, CancellationToken.None));
            Assert.That(ex!.Message, Does.Contain("closed the connection"));
        }

        [Test]
        public async Task AwaitResponseAsync_RefusedWithBodyInLaterRead_ShouldIncludeBody()
        {
            var body = "Connection only possible via local network.";
            var response = $"HTTP/1.1 403 Forbidden\r\nContent-Length: {body.Length}\r\n\r\n{body}";
            SetupChunkedReads(Encoding.ASCII.GetBytes(response), 20);

            var context = await _socketWrapper.AwaitResponseAsync(16 * 1024, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(context.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.Forbidden));
                Assert.That(context.BodyContent, Is.EqualTo(body));
            });
        }
    }
}
