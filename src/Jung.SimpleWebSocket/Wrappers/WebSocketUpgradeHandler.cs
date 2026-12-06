// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

// This code is based on source code from the System.Net.WebSockets project (https://github.com/dotnet/runtime/tree/main/src/libraries/System.Net.WebSockets)
// Original copyright holder: .NET Foundation
// License: MIT License (https://opensource.org/licenses/MIT)

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Helpers;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Wrappers;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Jung.SimpleWebSocket;

internal partial class WebSocketUpgradeHandler
{
    private const string _supportedVersion = "13";
    private const string _webSocketGUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private string? _acceptedProtocol;

    private readonly INetworkStream _networkStream;
    private readonly WebSocketHelper _webSocketHelper;

    // Regex for a valid request target: a path that starts with `/`, optionally followed by a query.
    // Only unreserved characters, sub-delimiters, `:`, `@`, `/` and percent-encoded bytes are allowed (RFC 3986), so no whitespace or control characters get into the request line.
    // `\z` is used instead of `$`, because `$` would also match before a trailing line feed.
    [GeneratedRegex(@"^\/(?:[a-zA-Z0-9\-._~!$&'()*+,;=:@\/]|%[0-9A-Fa-f]{2})*(?:\?(?:[a-zA-Z0-9\-._~!$&'()*+,;=:@\/?]|%[0-9A-Fa-f]{2})*)?\z", RegexOptions.Compiled)]
    private static partial Regex ValidWebSocketPathRegex();
    private static readonly Regex _validPathRegex = ValidWebSocketPathRegex();

    public WebSocketUpgradeHandler(INetworkStream networkStream)
    {
        _networkStream = networkStream;
        _webSocketHelper = new WebSocketHelper();
    }

    internal WebSocketUpgradeHandler(INetworkStream networkStream, WebSocketHelper webSocketHelper)
    {
        _networkStream = networkStream;
        _webSocketHelper = webSocketHelper;
    }

    /// <summary>
    /// Bytes that were read from the network past the end of the header section. They belong to the WebSocket.
    /// </summary>
    private ReadOnlyMemory<byte> _leftover = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Runs a handshake step and fails with a <see cref="WebSocketUpgradeException"/> if it takes longer than the timeout.
    /// </summary>
    /// <param name="timeout">The time allowed for the step.</param>
    /// <param name="cancellationToken">The token of the caller. Its cancellation is passed on unchanged.</param>
    /// <param name="action">The step to run.</param>
    internal static async Task RunWithHandshakeTimeoutAsync(TimeSpan timeout, CancellationToken cancellationToken, Func<CancellationToken, Task> action)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await action(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && timeoutSource.IsCancellationRequested)
        {
            throw new WebSocketUpgradeException("The WebSocket handshake timed out.", exception);
        }
    }

    /// <summary>
    /// Reads the HTTP header section up to and including the empty line. Bytes after it are kept for the WebSocket.
    /// </summary>
    /// <param name="maxHeaderBytes">The maximum size of the header section.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="HandshakeHeaderTooLargeException">The headers exceed <paramref name="maxHeaderBytes"/>.</exception>
    /// <exception cref="WebSocketUpgradeException">The peer closed the connection before the headers were complete.</exception>
    public async Task<WebContext> AwaitContextAsync(int maxHeaderBytes, CancellationToken cancellationToken)
    {
        var chunk = new byte[1024];
        var received = new List<byte>();
        var searchFrom = 0;

        while (true)
        {
            var bytesRead = await _networkStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                throw new WebSocketUpgradeException("The remote peer closed the connection during the handshake.");
            }
            received.AddRange(chunk.AsSpan(0, bytesRead));

            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(received);
            var index = span[searchFrom..].IndexOf("\r\n\r\n"u8);
            if (index >= 0)
            {
                var headerEnd = searchFrom + index + 4;
                if (headerEnd > maxHeaderBytes)
                {
                    throw new HandshakeHeaderTooLargeException(maxHeaderBytes);
                }
                _leftover = span[headerEnd..].ToArray();
                return new WebContext(Encoding.Latin1.GetString(span[..headerEnd]));
            }

            if (received.Count > maxHeaderBytes)
            {
                throw new HandshakeHeaderTooLargeException(maxHeaderBytes);
            }
            searchFrom = Math.Max(0, received.Count - 3);
        }
    }

    /// <summary>
    /// Reads the response of the server to the upgrade request. If the upgrade was refused, the body is read as well.
    /// </summary>
    /// <param name="maxHeaderBytes">The maximum size of the header section and of an error body.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<WebContext> AwaitResponseAsync(int maxHeaderBytes, CancellationToken cancellationToken)
    {
        var context = await AwaitContextAsync(maxHeaderBytes, cancellationToken).ConfigureAwait(false);

        if (context.StatusCode == HttpStatusCode.SwitchingProtocols ||
            !int.TryParse(context.Headers["Content-Length"], out var length) ||
            length <= 0 || length > maxHeaderBytes)
        {
            return context;
        }

        var body = new byte[length];
        var filled = Math.Min(length, _leftover.Length);
        _leftover[..filled].CopyTo(body);
        _leftover = _leftover[filled..];
        var chunk = new byte[Math.Min(1024, length)];
        while (filled < length)
        {
            var bytesRead = await _networkStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0) break;
            var take = Math.Min(bytesRead, length - filled);
            chunk.AsSpan(0, take).CopyTo(body.AsSpan(filled));
            filled += take;
        }

        var headerText = context.RawContent;
        return new WebContext(headerText + Encoding.UTF8.GetString(body, 0, filled));
    }

    public async Task AcceptWebSocketAsync(WebContext request, WebContext response, string? subProtocol, CancellationToken cancellationToken)
    {
        try
        {
            ValidateWebSocketHeaders(request);
            var protocol = request.GetConcatenatedHeaders("Sec-WebSocket-Protocol");
            if (ProcessWebSocketProtocolHeader(protocol, subProtocol, out var acceptProtocol))
            {
                response.Headers.Set("Sec-WebSocket-Protocol", acceptProtocol);
            }
            var secWebSocketKey = request.Headers["Sec-WebSocket-Key"];
            var secWebSocketAcceptString = ComputeWebSocketAccept(secWebSocketKey!);
            response.Headers.Set("Connection", "upgrade");
            response.Headers.Set("Upgrade", "websocket");
            response.Headers.Set("Sec-WebSocket-Accept", secWebSocketAcceptString);
            response.StatusCode = HttpStatusCode.SwitchingProtocols;
            await SendWebSocketResponseHeaders(response, cancellationToken).ConfigureAwait(false);
            _acceptedProtocol = subProtocol;
        }
        catch (WebSocketUpgradeException)
        {
            throw;
        }
        catch (Exception message)
        {
            throw new WebSocketException("Error while accepting the web socket", message);
        }
    }

    private async Task SendWebSocketResponseHeaders(WebContext context, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(
            $"HTTP/1.1 {(int)context.StatusCode} {context.StatusDescription}\r\n");
        AddHeaders(context, sb);
        CompleteHeaderSection(sb);

        byte[] responseBytes = Encoding.UTF8.GetBytes(sb.ToString());
        await _networkStream.WriteAsync(responseBytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendWebSocketRejectResponse(WebContext context, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(
            $"HTTP/1.1 {(int)context.StatusCode} {context.StatusDescription}\r\n");
        AddHeaders(context, sb);
        CompleteHeaderSection(sb);
        AddBody(context, sb);

        byte[] responseBytes = Encoding.UTF8.GetBytes(sb.ToString());
        await _networkStream.WriteAsync(responseBytes, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendWebSocketRequestHeaders(WebContext context, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(
            $"GET {context.RequestTarget} HTTP/1.1\r\n" +
            $"Host: {WebContext.FormatHostHeader(context.HostName, context.Port)}\r\n");
        AddHeaders(context, sb);
        CompleteHeaderSection(sb);

        byte[] responseBytes = Encoding.UTF8.GetBytes(sb.ToString());
        await _networkStream.WriteAsync(responseBytes, cancellationToken).ConfigureAwait(false);
    }

    private static void AddHeaders(WebContext response, StringBuilder sb)
    {
        foreach (string header in response.Headers)
        {
            var value = response.Headers[header];
            // A CR or LF in a header would let the caller (or data they pass on) inject additional headers or a second response.
            if (ContainsLineBreak(header) || (value != null && ContainsLineBreak(value)))
            {
                throw new WebSocketUpgradeException($"The header '{header.ReplaceLineEndings(" ")}' contains a line break, which is not allowed.");
            }
            sb.Append($"{header}: {value}\r\n");
        }
    }

    private static bool ContainsLineBreak(string text) => text.AsSpan().IndexOfAny('\r', '\n') >= 0;

    private static void CompleteHeaderSection(StringBuilder sb)
    {
        sb.Append("\r\n");
    }

    private static void AddBody(WebContext context, StringBuilder sb)
    {
        sb.Append(context.BodyContent);
    }

    /// <summary>
    /// Checks that a request is a valid WebSocket upgrade request (RFC 6455, section 4.2.1).
    /// </summary>
    /// <param name="context">The request to check.</param>
    /// <exception cref="WebSocketUpgradeException">The request is not a valid WebSocket upgrade request.</exception>
    internal static void ValidateWebSocketHeaders(WebContext context)
    {
        var requestLineParts = context.StatusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length != 3)
        {
            throw new WebSocketUpgradeException("Malformed request line");
        }

        if (!string.Equals(context.Method, "GET", StringComparison.Ordinal))
        {
            throw new WebSocketUpgradeException("A WebSocket upgrade request must use the GET method");
        }

        if (!string.Equals(context.HttpVersion, "HTTP/1.1", StringComparison.Ordinal))
        {
            throw new WebSocketUpgradeException("A WebSocket upgrade request must use HTTP/1.1");
        }

        if (!_validPathRegex.IsMatch(context.RequestTarget))
        {
            throw new WebSocketUpgradeException("Invalid request target");
        }

        if (!context.IsWebSocketRequest)
        {
            throw new WebSocketUpgradeException("Incoming request is no web socket request");
        }

        if (string.IsNullOrEmpty(context.Headers["Sec-WebSocket-Version"]))
        {
            throw new WebSocketUpgradeException("Missing Sec-WebSocket-Version header");
        }

        if (!string.Equals(context.Headers["Sec-WebSocket-Version"], _supportedVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new WebSocketUpgradeException("Unsupported Sec-WebSocket-Version");
        }

        var webSocketKey = context.Headers["Sec-WebSocket-Key"];
        if (string.IsNullOrWhiteSpace(webSocketKey))
        {
            throw new WebSocketUpgradeException("Missing Sec-WebSocket-Key header");
        }

        // The key is 16 random bytes, base64 encoded. A longer key does not fit into the buffer and is rejected as well.
        Span<byte> keyBytes = stackalloc byte[16];
        if (!Convert.TryFromBase64String(webSocketKey, keyBytes, out var written) || written != 16)
        {
            throw new WebSocketUpgradeException("Invalid Sec-WebSocket-Key");
        }
    }


    internal static bool ProcessWebSocketProtocolHeader(string? clientSecWebSocketProtocol, string? subProtocol, out string acceptProtocol)
    {
        acceptProtocol = string.Empty;
        if (string.IsNullOrEmpty(clientSecWebSocketProtocol))
        {
            // the client has not sent any Sec-WebSocket-Protocol header
            if (subProtocol != null)
            {
                // the server specified a protocol
                throw new WebSocketUpgradeException($"The WebSocket client did not request any protocols, but server attempted to accept '{subProtocol}' protocol(s).");
            }
            // the server should not send the protocol header
            return false;
        }

        if (subProtocol == null)
        {
            // The client requested protocols, but the server selected none.
            // The server must then not send a Sec-WebSocket-Protocol header at all (an empty one is invalid).
            return false;
        }

        string[] array = clientSecWebSocketProtocol.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        acceptProtocol = subProtocol;
        foreach (string b in array)
        {
            if (string.Equals(acceptProtocol, b, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        throw new WebSocketUpgradeException($"The WebSocket Client requested the following protocols: '{clientSecWebSocketProtocol}', but the server accepted '{subProtocol}' protocol(s).");
    }

    internal async Task SendUpgradeRequestAsync(WebContext requestContext, CancellationToken token)
    {
        // Generate a random Sec-WebSocket-Key: 16 cryptographically random bytes, base64 encoded
        var secWebSocketKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));

        ValidateRequestTarget(requestContext.RequestTarget);
        requestContext.Headers.Add("Upgrade", "websocket");
        requestContext.Headers.Add("Connection", "upgrade");
        requestContext.Headers.Add("Sec-WebSocket-Key", secWebSocketKey);
        requestContext.Headers.Add("Sec-WebSocket-Version", _supportedVersion);

        await SendWebSocketRequestHeaders(requestContext, token).ConfigureAwait(false);
    }

    private static void ValidateRequestTarget(string requestTarget)
    {
        // The target must be a path with an optional query. The leading `/` is added when the request context is created.
        if (!_validPathRegex.IsMatch(requestTarget))
        {
            throw new WebSocketException("Invalid request path");
        }
    }

    internal static void ValidateUpgradeResponse(WebContext response, WebContext requestContext)
    {
        if (response.IsEmpty)
        {
            throw new WebSocketUpgradeException("Empty response received");
        }

        // Check the status code. The reason phrase is free text and is not evaluated.
        if (response.StatusCode != HttpStatusCode.SwitchingProtocols)
        {
            if (!string.IsNullOrEmpty(response.BodyContent))
            {
                throw new WebSocketUpgradeException($"Connection not upgraded. The server returned: {response.BodyContent}");
            }
            throw new WebSocketUpgradeException("Invalid status code, expected '101 Switching Protocols'.");
        }

        // Check for required headers 'Upgrade: websocket' and 'Connection: upgrade'
        if (!response.ContainsHeader("Upgrade", "websocket") ||
            !response.ContainsHeader("Connection", "upgrade"))
        {
            throw new WebSocketUpgradeException("Invalid 'Upgrade' or 'Connection' header.");
        }

        // Extract the 'Sec-WebSocket-Accept' value from the server's response
        string? secWebSocketAccept = response.Headers["Sec-WebSocket-Accept"];
        if (string.IsNullOrEmpty(secWebSocketAccept))
        {
            throw new WebSocketUpgradeException("Missing 'Sec-WebSocket-Accept' header.");
        }

        // Generate the expected 'Sec-WebSocket-Accept' value by concatenating the Sec-WebSocket-Key and GUID
        string secWebSocketKey = requestContext.Headers["Sec-WebSocket-Key"]!;
        string expectedAcceptValue = ComputeWebSocketAccept(secWebSocketKey);

        // Compare the computed value with the server's response
        if (secWebSocketAccept != expectedAcceptValue)
        {
            throw new WebSocketUpgradeException("Invalid 'Sec-WebSocket-Accept' value.");
        }
    }

    // Method to compute the expected 'Sec-WebSocket-Accept' value
    private static string ComputeWebSocketAccept(string secWebSocketKey)
    {
        // Concatenate the Sec-WebSocket-Key and the GUID
        string combined = secWebSocketKey + _webSocketGUID;

        // Compute the SHA-1 hash
        byte[] hashBytes = SHA1.HashData(Encoding.UTF8.GetBytes(combined));

        // Convert the hash to a base64 string
        return Convert.ToBase64String(hashBytes);
    }

    /// <summary>
    /// Creates a new <see cref="WebSocket"/> instance from the current <see cref="NetworkStream"/>.
    /// </summary>
    /// <param name="isServer">Web socket should act as server</param>
    /// <param name="keepAliveInterval">The keep alive interval for the connection. Default is 30 seconds.</param>
    /// <returns></returns>
    internal IWebSocket CreateWebSocket(bool isServer, TimeSpan? keepAliveInterval = null)
    {
        keepAliveInterval ??= TimeSpan.FromSeconds(30);
        Stream stream = _leftover.IsEmpty ? _networkStream.Stream : new PrefixedStream(_leftover, _networkStream.Stream);
        _leftover = ReadOnlyMemory<byte>.Empty;
        return _webSocketHelper.CreateFromStream(stream, isServer, _acceptedProtocol, keepAliveInterval.Value);
    }

    internal async Task RejectWebSocketAsync(WebContext response, CancellationToken cancellationToken)
    {
        // This header is optional, but recommended to inform the client that the connection will be closed
        response.Headers.Set("Connection", "close");

        // If there is body content, ensure Content-Type and Content-Length headers are set
        if (!string.IsNullOrEmpty(response.BodyContent))
        {
            // Set default Content-Type if not already set
            if (response.Headers["Content-Type"] == null)
            {
                response.Headers.Add("Content-Type", "text/plain");
            }
            // Content-Length is the number of bytes, not characters. The body is sent as UTF-8.
            response.Headers.Set("Content-Length", Encoding.UTF8.GetByteCount(response.BodyContent).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // Send the rejection response
        await SendWebSocketRejectResponse(response, cancellationToken).ConfigureAwait(false);
    }
}