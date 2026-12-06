// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Models;
using NUnit.Framework;

// internals of the simple web socket project are visible to the test project
// because of the InternalsVisibleTo attribute in the AssemblyInfo.cs

namespace Jung.SimpleWebSocket.UnitTests
{
    [TestFixture]
    internal class WebContextTest
    {
        private const string WebSocketUpgradeRequest =
            "GET /chat HTTP/1.1\r\n" +
            "Host: localhost:8080\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: x3JJHMbDL1EzLkh9GBhXDw==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";

        private WebContext _requestContext;

        [SetUp]
        public void SetUp()
        {
            _requestContext = new WebContext(WebSocketUpgradeRequest);
        }

        [Test]
        public void HostName_ShouldReturnCorrectHostName()
        {
            // Act
            var hostName = _requestContext.HostName;

            // Assert
            Assert.That(hostName, Is.EqualTo("localhost"));
        }

        [Test]
        public void HostName_ShouldThrowException_WhenHostHeaderIsMissing()
        {
            // Arrange
            var invalidRequest = new WebContext("GET / HTTP/1.1\r\n\r\n");

            // Act & Assert
            var ex = Assert.Throws<WebSocketUpgradeException>(() => { var hostName = invalidRequest.HostName; });
            Assert.That(ex.Message, Is.EqualTo("Host header is missing"));
        }

        [Test]
        public void Port_ShouldReturnCorrectPort()
        {
            // Act
            var port = _requestContext.Port;

            // Assert
            Assert.That(port, Is.EqualTo(8080));
        }

        [Test]
        public void Port_ShouldReturnDefaultPort_WhenPortIsNotSpecified()
        {
            // Arrange
            var requestWithoutPort = new WebContext("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");

            // Act
            var port = requestWithoutPort.Port;

            // Assert
            Assert.That(port, Is.EqualTo(80));
        }

        [Test]
        public void RequestPath_ShouldReturnCorrectRequestPath()
        {
            // Act
            var requestPath = _requestContext.RequestPath;

            // Assert
            Assert.That(requestPath, Is.EqualTo("/chat"));
        }

        [Test]
        public void RequestPath_ShouldThrowException_WhenRequestLineIsMissing()
        {
            // Arrange
            var invalidRequest = new WebContext("\r\n");

            // Act & Assert
            var ex = Assert.Throws<WebSocketUpgradeException>(() => { var requestPath = invalidRequest.RequestPath; });
            Assert.That(ex.Message, Is.EqualTo("Status line is missing"));
        }

        [Test]
        public void IsWebSocketRequest_ShouldReturnTrue_WhenHeadersContainWebSocketUpgrade()
        {
            // Act
            var result = _requestContext.IsWebSocketRequest;

            // Assert
            Assert.That(result, Is.True);
        }

        [Test]
        public void IsWebSocketRequest_ShouldReturnFalse_WhenHeadersDoNotContainWebSocketUpgrade()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n" +
                          "Connection: keep-alive\r\n";
            var context = new WebContext(content);

            // Act
            var result = context.IsWebSocketRequest;

            // Assert
            Assert.That(result, Is.False);
        }

        [Test]
        public void ContainsHeader_ShouldReturnTrue_WhenHeaderContainsValue()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n" +
                          "Custom-Header: value1, value2\r\n";
            var context = new WebContext(content);

            // Act
            var containsValue1 = context.ContainsHeader("Custom-Header", "value1");
            var containsValue2 = context.ContainsHeader("Custom-Header", "value2");

            // Assert
            Assert.Multiple(() =>
            {
                Assert.That(containsValue1, Is.True);
                Assert.That(containsValue2, Is.True);
            });
        }

        [Test]
        public void ContainsHeader_ShouldReturnFalse_WhenHeaderDoesNotContainValue()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n" +
                          "Custom-Header: value1, value2\r\n";
            var context = new WebContext(content);

            // Act
            var result = context.ContainsHeader("Custom-Header", "value3");

            // Assert
            Assert.That(result, Is.False);
        }

        [Test]
        public void StatusLine_ShouldReturnFirstLineOfContent()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n";
            var context = new WebContext(content);

            // Act
            var result = context.StatusLine;

            // Assert
            Assert.That(result, Is.EqualTo("GET /chat HTTP/1.1"));
        }

        [Test]
        public void StatusLine_ShouldThrowException_WhenContentIsEmpty()
        {
            // Arrange
            var context = new WebContext(string.Empty);

            // Act & Assert
            Assert.Throws<WebSocketUpgradeException>(() => { var _ = context.StatusLine; });
        }

        [Test]
        public void RequestLine_ShouldReturnFirstLineOfContent()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n";
            var context = new WebContext(content);

            // Act
            var result = context.RequestLine;

            // Assert
            Assert.That(result, Is.EqualTo("GET /chat HTTP/1.1"));
        }

        [Test]
        public void RequestLine_ShouldThrowException_WhenContentIsEmpty()
        {
            // Arrange
            var context = new WebContext(string.Empty);

            // Act & Assert
            Assert.Throws<WebSocketUpgradeException>(() => { var _ = context.RequestLine; });
        }

        [Test]
        public void GetAllHeaderValues_ShouldHandleOneHeaderValueCorrectly()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n" +
                          "Custom-Header: value1\r\n";
            var context = new WebContext(content);
            // Act
            var result = context.GetAllHeaderValues("Custom-Header");
            // Assert
            Assert.That(result, Is.EquivalentTo(new[] { "value1" }));
        }

        [Test]
        public void GetAllHeaderValues_ShouldHandleMultipleHeaderValuesCorrectly()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n" +
                          "Custom-Header: value1, value2\r\n" +
                          "Custom-Header: value3, value4\r\n";
            var context = new WebContext(content);
            // Act
            var result = context.GetAllHeaderValues("Custom-Header");
            // Assert
            Assert.That(result, Is.EquivalentTo(new[] { "value1", "value2", "value3", "value4" }));
        }


        [Test]
        public void GetAllHeaderValues_ShouldReturnEmptyCollectionIfHeaderDoesNotExist()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n";

            var context = new WebContext(content);
            // Act
            var result = context.GetAllHeaderValues("Custom-Header");
            // Assert
            Assert.That(result, Is.Empty);
        }

        [Test]
        public void GetConcatenatedHeaders_ShouldReturnCorrectValue()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n" +
                          "Host: server.example.com\r\n" +
                          "Custom-Header: value1, value2\r\n" +
                          "Custom-Header: value3, value4\r\n";
            var context = new WebContext(content);
            // Act
            var result = context.GetConcatenatedHeaders("Custom-Header");
            // Assert
            Assert.That(result, Is.EqualTo("value1, value2, value3, value4"));
        }

        [Test]
        public void GetConcatenatedHeaders_ShouldReturnNullIfHeaderDoesNotExist()
        {
            // Arrange
            var content = "GET /chat HTTP/1.1\r\n";
            var context = new WebContext(content);
            // Act
            var result = context.GetConcatenatedHeaders("Custom-Header");
            // Assert
            Assert.That(result, Is.Null);
        }

        private static string Request(string headers, string requestLine = "GET /chat HTTP/1.1") =>
            requestLine + "\r\n" + headers + "\r\n\r\n";

        [TestCase("Connection: keep-alive\r\nUpgrade: websocket")]
        [TestCase("Connection: Upgrade\r\nUpgrade: h2c")]
        [TestCase("Upgrade: websocket")]
        [TestCase("Connection: Upgrade")]
        public void IsWebSocketRequest_ShouldReturnFalse_WhenOnlyOneOfConnectionAndUpgradeMatches(string headers)
        {
            var context = new WebContext(Request("Host: localhost\r\n" + headers));

            Assert.That(context.IsWebSocketRequest, Is.False);
        }

        [Test]
        public void IsWebSocketRequest_ShouldReturnTrue_WhenConnectionHeaderListsSeveralTokens()
        {
            var context = new WebContext(Request("Host: localhost\r\nConnection: keep-alive, Upgrade\r\nUpgrade: WebSocket"));

            Assert.That(context.IsWebSocketRequest, Is.True);
        }

        [Test]
        public void RequestPath_And_Query_ShouldBeExposedSeparately()
        {
            var context = new WebContext(Request("Host: localhost", "GET /chat/room?token=abc&x=1 HTTP/1.1"));

            Assert.Multiple(() =>
            {
                Assert.That(context.RequestPath, Is.EqualTo("/chat/room"));
                Assert.That(context.Query, Is.EqualTo("?token=abc&x=1"));
                Assert.That(context.RequestTarget, Is.EqualTo("/chat/room?token=abc&x=1"));
            });
        }

        [Test]
        public void Query_ShouldBeEmpty_WhenRequestHasNoQuery()
        {
            Assert.That(_requestContext.Query, Is.EqualTo(string.Empty));
        }

        [Test]
        public void Method_And_HttpVersion_ShouldBeParsedFromRequestLine()
        {
            Assert.Multiple(() =>
            {
                Assert.That(_requestContext.Method, Is.EqualTo("GET"));
                Assert.That(_requestContext.HttpVersion, Is.EqualTo("HTTP/1.1"));
            });
        }

        [TestCase("chat", "/chat")]
        [TestCase("/chat?token=abc", "/chat?token=abc")]
        [TestCase("?token=abc", "/?token=abc")]
        [TestCase("", "/")]
        public void CreateRequest_ShouldAddMissingLeadingSlash(string requestPath, string expectedTarget)
        {
            var context = WebContext.CreateRequest("localhost", 8080, requestPath);

            Assert.That(context.RequestTarget, Is.EqualTo(expectedTarget));
        }

        [TestCase("[::1]:8080", "::1", 8080)]
        [TestCase("[::1]", "::1", 80)]
        [TestCase("[2001:db8::7]:443", "2001:db8::7", 443)]
        [TestCase("localhost:8080", "localhost", 8080)]
        [TestCase("localhost", "localhost", 80)]
        [TestCase("localhost:", "localhost", 80)]
        [TestCase("192.168.0.1:9000", "192.168.0.1", 9000)]
        public void HostName_And_Port_ShouldParseHostHeader(string hostHeader, string expectedHost, int expectedPort)
        {
            var context = new WebContext(Request("Host: " + hostHeader));

            Assert.Multiple(() =>
            {
                Assert.That(context.HostName, Is.EqualTo(expectedHost));
                Assert.That(context.Port, Is.EqualTo(expectedPort));
            });
        }

        [TestCase("localhost:abc")]
        [TestCase("localhost:0")]
        [TestCase("localhost:65536")]
        [TestCase("localhost:-1")]
        [TestCase("localhost:99999999999")]
        [TestCase("::1")]
        [TestCase("[::1")]
        [TestCase("[::1]x")]
        [TestCase(":8080")]
        public void HostName_ShouldThrowUpgradeException_WhenHostHeaderIsInvalid(string hostHeader)
        {
            var context = new WebContext(Request("Host: " + hostHeader));

            Assert.Throws<WebSocketUpgradeException>(() => { var _ = context.HostName; });
            Assert.Throws<WebSocketUpgradeException>(() => { var _ = context.Port; });
        }

        [TestCase("localhost", 80, "localhost:80")]
        [TestCase("::1", 8080, "[::1]:8080")]
        [TestCase("[::1]", 8080, "[::1]:8080")]
        [TestCase("fe80::1%12", 8080, "[fe80::1]:8080")]
        [TestCase("127.0.0.1", 9, "127.0.0.1:9")]
        public void FormatHostHeader_ShouldBracketIPv6Addresses(string host, int port, string expected)
        {
            Assert.That(WebContext.FormatHostHeader(host, port), Is.EqualTo(expected));
        }

        [Test]
        public void StatusCode_ShouldIgnoreReasonPhrase()
        {
            var context = new WebContext("HTTP/1.1 101 Anything Goes Here\r\n\r\n");

            Assert.That(context.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.SwitchingProtocols));
        }

        [TestCase("HTTP/1.1 abc Nope")]
        [TestCase("HTTP/1.1 99999999999 Nope")]
        [TestCase("HTTP/1.1 -5 Nope")]
        [TestCase("HTTP/1.1")]
        public void StatusCode_ShouldThrowUpgradeException_WhenInvalid(string statusLine)
        {
            var context = new WebContext(statusLine + "\r\n\r\n");

            Assert.Throws<WebSocketUpgradeException>(() => { var _ = context.StatusCode; });
        }
    }
}
