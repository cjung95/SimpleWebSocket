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
                .Setup(h => h.CreateFromStream(It.IsAny<Stream>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
                .Callback<Stream, bool, string?, TimeSpan, TimeSpan>((stream, _, _, _, _) => captured = stream)
                .Returns(new Mock<IWebSocket>().Object);

            await _socketWrapper.AwaitContextAsync(16 * 1024, CancellationToken.None);
            _socketWrapper.CreateWebSocket(isServer: true, new SimpleWebSocketServerOptions());

            var buffer = new byte[16];
            var total = 0;
            int read;
            while ((read = await captured!.ReadAsync(buffer.AsMemory(total))) > 0) total += read;
            Assert.That(buffer[..total], Is.EqualTo(frame.Append((byte)0x99).ToArray()));
        }

        [Test]
        public async Task CreateWebSocket_PassesKeepAliveSettingsToTheHelper()
        {
            SetupChunkedReads(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"), 1024);
            _mockNetworkStream.SetupGet(ns => ns.Stream).Returns(new MemoryStream());
            var created = new Mock<IWebSocket>().Object;
            _mockWebSocketHelper
                .Setup(h => h.CreateFromStream(It.IsAny<Stream>(), false, It.IsAny<string?>(), TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(3)))
                .Returns(created);
            await _socketWrapper.AwaitContextAsync(16 * 1024, CancellationToken.None);

            var webSocket = _socketWrapper.CreateWebSocket(isServer: false,
                new SimpleWebSocketClientOptions { KeepAliveInterval = TimeSpan.FromSeconds(7), KeepAliveTimeout = TimeSpan.FromSeconds(3) });

            Assert.That(webSocket, Is.SameAs(created));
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

        private const string ValidKey = "x3JJHMbDL1EzLkh9GBhXDw==";

        private static WebContext UpgradeRequest(
            string requestLine = "GET /chat HTTP/1.1",
            string connection = "Connection: Upgrade",
            string upgrade = "Upgrade: websocket",
            string version = "Sec-WebSocket-Version: 13",
            string key = "Sec-WebSocket-Key: " + ValidKey,
            string extra = "") =>
            new(string.Join("\r\n", new[] { requestLine, "Host: localhost", connection, upgrade, version, key, extra }
                .Where(line => line.Length > 0)) + "\r\n\r\n");

        private void CaptureWrites()
        {
            var written = new StringBuilder();
            _mockNetworkStream
                .Setup(ns => ns.WriteAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
                .Callback<byte[], CancellationToken>((buffer, _) => written.Append(Encoding.UTF8.GetString(buffer)));
            _written = written;
        }

        private StringBuilder _written = new();

        [Test]
        public void ValidateWebSocketHeaders_ShouldAcceptValidRequest()
        {
            Assert.DoesNotThrow(() => WebSocketUpgradeHandler.ValidateWebSocketHeaders(UpgradeRequest()));
        }

        [Test]
        public void ValidateWebSocketHeaders_ShouldAcceptQueryString()
        {
            Assert.DoesNotThrow(() => WebSocketUpgradeHandler.ValidateWebSocketHeaders(UpgradeRequest("GET /chat?token=a%20b&x=1 HTTP/1.1")));
        }

        private static IEnumerable<TestCaseData> InvalidRequests()
        {
            yield return new TestCaseData(UpgradeRequest(requestLine: "POST /chat HTTP/1.1")).SetName("Method is POST");
            yield return new TestCaseData(UpgradeRequest(requestLine: "get /chat HTTP/1.1")).SetName("Method is lower case");
            yield return new TestCaseData(UpgradeRequest(requestLine: "GET /chat HTTP/1.0")).SetName("HTTP/1.0");
            yield return new TestCaseData(UpgradeRequest(requestLine: "GET /chat")).SetName("No HTTP version");
            yield return new TestCaseData(UpgradeRequest(requestLine: "GET http://localhost/chat HTTP/1.1")).SetName("Absolute-form target");
            yield return new TestCaseData(UpgradeRequest(requestLine: "GET /chat\\x HTTP/1.1")).SetName("Invalid character in target");
            yield return new TestCaseData(UpgradeRequest(connection: "Connection: keep-alive")).SetName("Connection is not Upgrade");
            yield return new TestCaseData(UpgradeRequest(upgrade: "Upgrade: h2c")).SetName("Upgrade is not websocket");
            yield return new TestCaseData(UpgradeRequest(connection: "")).SetName("No Connection header");
            yield return new TestCaseData(UpgradeRequest(upgrade: "")).SetName("No Upgrade header");
            yield return new TestCaseData(UpgradeRequest(version: "")).SetName("No version");
            yield return new TestCaseData(UpgradeRequest(version: "Sec-WebSocket-Version: 8")).SetName("Wrong version");
            yield return new TestCaseData(UpgradeRequest(key: "")).SetName("No key");
            yield return new TestCaseData(UpgradeRequest(key: "Sec-WebSocket-Key:   ")).SetName("Blank key");
            yield return new TestCaseData(UpgradeRequest(key: "Sec-WebSocket-Key: not base64!")).SetName("Key is no base64");
            yield return new TestCaseData(UpgradeRequest(key: "Sec-WebSocket-Key: " + Convert.ToBase64String(new byte[8]))).SetName("Key too short");
            yield return new TestCaseData(UpgradeRequest(key: "Sec-WebSocket-Key: " + Convert.ToBase64String(new byte[32]))).SetName("Key too long");
            yield return new TestCaseData(UpgradeRequest(extra: "Sec-WebSocket-Key: " + ValidKey)).SetName("Key twice");
        }

        [TestCaseSource(nameof(InvalidRequests))]
        public void ValidateWebSocketHeaders_ShouldReject(WebContext request)
        {
            Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ValidateWebSocketHeaders(request));
        }

        [Test]
        public void AcceptWebSocketAsync_ShouldThrow_WhenKeyIsMissing()
        {
            Assert.ThrowsAsync<WebSocketUpgradeException>(() =>
                _socketWrapper.AcceptWebSocketAsync(UpgradeRequest(key: ""), new WebContext(), null, CancellationToken.None));
        }

        [Test]
        public async Task AcceptWebSocketAsync_ShouldNotSendProtocolHeader_WhenServerSelectsNone()
        {
            CaptureWrites();
            var request = UpgradeRequest(extra: "Sec-WebSocket-Protocol: foo, bar");

            await _socketWrapper.AcceptWebSocketAsync(request, new WebContext(), null, CancellationToken.None);

            Assert.That(_written.ToString(), Does.Contain("101 Switching Protocols").And.Not.Contain("Sec-WebSocket-Protocol"));
        }

        [Test]
        public async Task AcceptWebSocketAsync_ShouldSendSelectedProtocol()
        {
            CaptureWrites();
            var request = UpgradeRequest(extra: "Sec-WebSocket-Protocol: foo, bar");

            await _socketWrapper.AcceptWebSocketAsync(request, new WebContext(), "bar", CancellationToken.None);

            Assert.That(_written.ToString(), Does.Contain("Sec-WebSocket-Protocol: bar\r\n"));
        }

        [Test]
        public void ProcessWebSocketProtocolHeader_ShouldReturnFalse_WhenServerSelectsNone()
        {
            var sendHeader = WebSocketUpgradeHandler.ProcessWebSocketProtocolHeader("foo, bar", null, out var accepted);

            Assert.Multiple(() =>
            {
                Assert.That(sendHeader, Is.False);
                Assert.That(accepted, Is.Empty);
            });
        }

        [Test]
        public void AcceptWebSocketAsync_ShouldThrow_WhenHeaderValueContainsLineBreak()
        {
            var response = new WebContext();
            response.Headers.Add("X-Custom", "ok\r\nInjected: yes");

            Assert.ThrowsAsync<WebSocketUpgradeException>(() =>
                _socketWrapper.AcceptWebSocketAsync(UpgradeRequest(), response, null, CancellationToken.None));
        }

        [Test]
        public void RejectWebSocketAsync_ShouldThrow_WhenHeaderValueContainsLineBreak()
        {
            CaptureWrites();
            var response = new WebContext { StatusCode = System.Net.HttpStatusCode.Forbidden };
            response.Headers.Add("X-Custom", "ok\nInjected: yes");

            Assert.ThrowsAsync<WebSocketUpgradeException>(() => _socketWrapper.RejectWebSocketAsync(response, CancellationToken.None));
            Assert.That(_written.ToString(), Does.Not.Contain("Injected"));
        }

        [Test]
        public void RejectWebSocketAsync_ShouldThrow_WhenHeaderNameContainsLineBreak()
        {
            var response = new WebContext { StatusCode = System.Net.HttpStatusCode.Forbidden };
            response.Headers.Add("X-Custom\r\nInjected", "yes");

            Assert.ThrowsAsync<WebSocketUpgradeException>(() => _socketWrapper.RejectWebSocketAsync(response, CancellationToken.None));
        }

        [Test]
        public async Task RejectWebSocketAsync_ShouldSendUtf8ByteCountAsContentLength()
        {
            var bytes = new List<byte>();
            _mockNetworkStream
                .Setup(ns => ns.WriteAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
                .Callback<byte[], CancellationToken>((buffer, _) => bytes.AddRange(buffer));
            var response = new WebContext { StatusCode = System.Net.HttpStatusCode.Forbidden, BodyContent = "äöü€" };

            await _socketWrapper.RejectWebSocketAsync(response, CancellationToken.None);

            var text = Encoding.UTF8.GetString(bytes.ToArray());
            var separator = text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
            var body = bytes.Skip(Encoding.UTF8.GetByteCount(text[..separator])).ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(body, Has.Length.EqualTo(9));
                Assert.That(text, Does.Contain("Content-Length: 9\r\n"));
            });
        }

        [Test]
        public async Task SendUpgradeRequestAsync_ShouldSendQueryString()
        {
            CaptureWrites();
            var requestContext = WebContext.CreateRequest("localhost", 8080, "/chat?token=abc");

            await _socketWrapper.SendUpgradeRequestAsync(requestContext, CancellationToken.None);

            Assert.That(_written.ToString(), Does.StartWith("GET /chat?token=abc HTTP/1.1\r\n"));
        }

        [Test]
        public async Task SendUpgradeRequestAsync_ShouldAddMissingLeadingSlash()
        {
            CaptureWrites();
            var requestContext = WebContext.CreateRequest("localhost", 8080, "chat?token=abc");

            await _socketWrapper.SendUpgradeRequestAsync(requestContext, CancellationToken.None);

            Assert.That(_written.ToString(), Does.StartWith("GET /chat?token=abc HTTP/1.1\r\n"));
        }

        [TestCase("/a b")]
        [TestCase("/a\nb")]
        [TestCase("/a\r\nX-Injected: 1")]
        [TestCase("/chat\n")]
        [TestCase("/chat?x=a b")]
        [TestCase("/chat#fragment")]
        [TestCase("/chat%zz")]
        public void SendUpgradeRequestAsync_ShouldRejectInvalidTarget(string requestPath)
        {
            var requestContext = WebContext.CreateRequest("localhost", 8080, requestPath);

            Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(() =>
                _socketWrapper.SendUpgradeRequestAsync(requestContext, CancellationToken.None));
        }

        [Test]
        public async Task SendUpgradeRequestAsync_ShouldBracketIPv6AddressInHostHeader()
        {
            CaptureWrites();
            var requestContext = WebContext.CreateRequest("::1", 8080, "/");

            await _socketWrapper.SendUpgradeRequestAsync(requestContext, CancellationToken.None);

            Assert.That(_written.ToString(), Does.Contain("\r\nHost: [::1]:8080\r\n"));
        }

        [Test]
        public async Task SendUpgradeRequestAsync_ShouldSendRandomSixteenByteKey()
        {
            var keys = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                CaptureWrites();
                var requestContext = WebContext.CreateRequest("localhost", 80, "/");
                await _socketWrapper.SendUpgradeRequestAsync(requestContext, CancellationToken.None);
                keys.Add(requestContext.Headers["Sec-WebSocket-Key"]!);
            }

            Assert.Multiple(() =>
            {
                Assert.That(Convert.FromBase64String(keys[0]), Has.Length.EqualTo(16));
                Assert.That(keys[0], Is.Not.EqualTo(keys[1]));
            });
        }

        private static string AcceptFor(string key) =>
            Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

        [Test]
        public void ValidateUpgradeResponse_ShouldAccept101WithAnyReasonPhrase()
        {
            var requestContext = WebContext.CreateRequest("localhost", 80, "/");
            requestContext.Headers.Add("Sec-WebSocket-Key", ValidKey);
            var response = new WebContext($"HTTP/1.1 101 Whatever\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {AcceptFor(ValidKey)}\r\n\r\n");

            Assert.DoesNotThrow(() => WebSocketUpgradeHandler.ValidateUpgradeResponse(response, requestContext));
        }

        [Test]
        public void ValidateUpgradeResponse_ShouldReject_WhenReasonPhraseSaysSwitchingProtocolsButCodeDiffers()
        {
            var requestContext = WebContext.CreateRequest("localhost", 80, "/");
            requestContext.Headers.Add("Sec-WebSocket-Key", ValidKey);
            var response = new WebContext($"HTTP/1.1 200 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {AcceptFor(ValidKey)}\r\n\r\n");

            Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ValidateUpgradeResponse(response, requestContext));
        }

        [Test]
        public void ValidateUpgradeResponse_ShouldThrowUpgradeException_WhenStatusCodeIsNotANumber()
        {
            var requestContext = WebContext.CreateRequest("localhost", 80, "/");
            var response = new WebContext("HTTP/1.1 abc Switching Protocols\r\nUpgrade: websocket\r\n\r\n");

            Assert.Throws<WebSocketUpgradeException>(() => WebSocketUpgradeHandler.ValidateUpgradeResponse(response, requestContext));
        }
    }
}
