// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Exceptions;
using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Jung.SimpleWebSocket.Models;


/// <summary>
/// Represents the context of a web request.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="WebContext"/> class.
/// </remarks>
/// <param name="content">The content of the web request.</param>
public partial class WebContext(string? content = null)
{

    /// <summary>
    /// The content of the web request.
    /// </summary>
    private readonly string _content = content ?? string.Empty;

    /// <summary>
    /// The headers of the web request.
    /// </summary>
    private NameValueCollection? _headers;

    /// <summary>
    /// The host name of the web request.
    /// </summary>
    private string? _hostName;

    /// <summary>
    /// The port of the web request.
    /// </summary>
    private int _port;

    /// <summary>
    /// The request target (path and optional query) of the web request.
    /// </summary>
    private string? _requestTarget = null;

    /// <summary>
    /// The status code of the context.
    /// </summary>
    private HttpStatusCode? _statusCode;


    // A Regular Expression to split a string by uppercase letters.
    [GeneratedRegex(@"(?<!^)(?=[A-Z])")]
    private static partial Regex SplitByUppercaseRegex();
    private static readonly Regex _splitByUppercaseRegex = SplitByUppercaseRegex();

    /// <summary>
    /// The body content.
    /// </summary>
    private string? _bodyContent = null;

    /// <summary>
    /// Gets the headers.
    /// </summary>
    public NameValueCollection Headers
    {
        get
        {
            _headers ??= ParseHeaders();
            return _headers;
        }
    }

    /// <summary>
    /// Gets or Sets the body content.
    /// </summary>
    public string BodyContent
    {
        get
        {
            if (_bodyContent == null)
            {
                var parts = _content.Split("\r\n\r\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                _bodyContent = parts.Length > 1 ? parts[1] : string.Empty;
            }
            return _bodyContent;
        }
        set
        {
            if (BodyContent != string.Empty)
            {
                throw new WebSocketUpgradeException("Body content is already set");
            }
            _bodyContent = value;
        }
    }

    /// <summary>
    /// Gets the host name of the web request.
    /// </summary>
    /// <remarks>
    /// For an IPv6 address the host name is returned without the surrounding brackets (for example <c>::1</c>).
    /// </remarks>
    /// <exception cref="WebSocketUpgradeException">The Host header is missing or invalid.</exception>
    public string HostName
    {
        get
        {
            EnsureHostParsed();
            return _hostName!;
        }
        private set
        {
            _hostName = value;
        }
    }

    /// <summary>
    /// Gets the port of the web request. If the Host header contains no port, 80 is returned.
    /// </summary>
    /// <exception cref="WebSocketUpgradeException">The Host header contains an invalid port.</exception>
    public int Port
    {
        get
        {
            if (_port == 0)
            {
                if (Headers["Host"] != null)
                {
                    EnsureHostParsed();
                }
                if (_port == 0)
                {
                    _port = 80;
                }
            }
            return _port;
        }
        private set
        {
            _port = value;
        }
    }

    /// <summary>
    /// Parses the Host header, if host name and port were not set explicitly.
    /// </summary>
    private void EnsureHostParsed()
    {
        if (_hostName != null)
        {
            return;
        }

        var hostHeader = Headers["Host"] ?? throw new WebSocketUpgradeException("Host header is missing");
        ParseHostHeader(hostHeader, out var host, out var port);
        _hostName = host;
        if (_port == 0)
        {
            _port = port ?? 80;
        }
    }

    /// <summary>
    /// Splits the value of a Host header into host name and port. IPv6 addresses must be enclosed in brackets.
    /// </summary>
    /// <param name="hostHeader">The value of the Host header.</param>
    /// <param name="host">The host name, without brackets.</param>
    /// <param name="port">The port, or <c>null</c> if the header contains none.</param>
    /// <exception cref="WebSocketUpgradeException">The value is not a valid Host header.</exception>
    internal static void ParseHostHeader(string hostHeader, out string host, out int? port)
    {
        hostHeader = hostHeader.Trim();
        string? portText = null;

        if (hostHeader.StartsWith('['))
        {
            var closingBracket = hostHeader.IndexOf(']');
            if (closingBracket < 0)
            {
                throw new WebSocketUpgradeException("Invalid Host header: the closing bracket of the IPv6 address is missing");
            }
            host = hostHeader[1..closingBracket];
            var rest = hostHeader[(closingBracket + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                {
                    throw new WebSocketUpgradeException("Invalid Host header: unexpected characters after the IPv6 address");
                }
                portText = rest[1..];
            }
        }
        else
        {
            var colon = hostHeader.IndexOf(':');
            if (colon < 0)
            {
                host = hostHeader;
            }
            else
            {
                if (hostHeader.IndexOf(':', colon + 1) >= 0)
                {
                    throw new WebSocketUpgradeException("Invalid Host header: an IPv6 address must be enclosed in brackets");
                }
                host = hostHeader[..colon];
                portText = hostHeader[(colon + 1)..];
            }
        }

        if (host.Length == 0)
        {
            throw new WebSocketUpgradeException("Invalid Host header: the host name is empty");
        }

        port = null;
        if (!string.IsNullOrEmpty(portText))
        {
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort) || parsedPort < 1 || parsedPort > 65535)
            {
                throw new WebSocketUpgradeException("Invalid Host header: the port is not a number between 1 and 65535");
            }
            port = parsedPort;
        }
    }

    /// <summary>
    /// Formats host name and port for a Host header. IPv6 addresses are enclosed in brackets and lose their zone id.
    /// </summary>
    /// <param name="hostName">The host name or IP address.</param>
    /// <param name="port">The port.</param>
    /// <returns>The value for the Host header.</returns>
    internal static string FormatHostHeader(string hostName, int port)
    {
        if (!hostName.StartsWith('[') && IPAddress.TryParse(hostName, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var zone = hostName.IndexOf('%');
            hostName = $"[{(zone >= 0 ? hostName[..zone] : hostName)}]";
        }
        return $"{hostName}:{port}";
    }

    /// <summary>
    /// Gets the request target of the web request: the path including the query, as it is written in the request line.
    /// </summary>
    /// <exception cref="WebSocketUpgradeException">The request line contains no request target.</exception>
    public string RequestTarget
    {
        get
        {
            if (_requestTarget == null)
            {
                var parts = StatusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    throw new WebSocketUpgradeException("Request target is missing");
                }
                _requestTarget = parts[1];
            }
            return _requestTarget;
        }
        private set
        {
            _requestTarget = value;
        }
    }

    /// <summary>
    /// Gets the path of the web request, without the query. For <c>/chat?token=abc</c> this is <c>/chat</c>.
    /// </summary>
    public string RequestPath
    {
        get
        {
            var target = RequestTarget;
            var queryStart = target.IndexOf('?');
            return queryStart < 0 ? target : target[..queryStart];
        }
    }

    /// <summary>
    /// Gets the query of the web request including the leading <c>?</c>, or an empty string if there is none.
    /// For <c>/chat?token=abc</c> this is <c>?token=abc</c>.
    /// </summary>
    public string Query
    {
        get
        {
            var target = RequestTarget;
            var queryStart = target.IndexOf('?');
            return queryStart < 0 ? string.Empty : target[queryStart..];
        }
    }

    /// <summary>
    /// Gets the HTTP method of the request, for example <c>GET</c>.
    /// </summary>
    /// <exception cref="WebSocketUpgradeException">The request line is empty.</exception>
    public string Method
    {
        get
        {
            var parts = StatusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 ? parts[0] : string.Empty;
        }
    }

    /// <summary>
    /// Gets the HTTP version of the request, for example <c>HTTP/1.1</c>. Empty if the request line contains none.
    /// </summary>
    /// <exception cref="WebSocketUpgradeException">The request line is empty.</exception>
    public string HttpVersion
    {
        get
        {
            var parts = StatusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 2 ? parts[2] : string.Empty;
        }
    }

    /// <summary>
    /// Gets or sets the status code of the context
    /// </summary>
    public HttpStatusCode StatusCode
    {
        get
        {
            if (_statusCode == null)
            {
                var parts = StatusLine.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    throw new WebSocketUpgradeException("Status code is missing");
                }
                if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code < 100 || code > 999)
                {
                    throw new WebSocketUpgradeException("Status code is invalid");
                }
                _statusCode = (HttpStatusCode)code;
            }
            return _statusCode.Value;
        }
        set
        {
            _statusCode = value;
        }
    }

    /// <summary>
    /// Parses the headers of the web request.
    /// </summary>
    /// <returns>The parsed headers.</returns>
    private NameValueCollection ParseHeaders()
    {
        var headers = new NameValueCollection();
        var contentLines = GetContentLines();
        for (int i = 1; i < contentLines.Length; i++)
        {
            var line = contentLines[i];
            int separatorIndex = line.IndexOf(':');
            if (separatorIndex > 0)
            {
                // we simply add the header name and value to the collection
                // if a value is comma-separated, we handle it when it is accessed
                string headerName = line[..separatorIndex].Trim();
                string headerValue = line[(separatorIndex + 1)..].Trim();
                headers.Add(headerName, headerValue);
            }
        }
        return headers;
    }

    /// <summary>
    /// Creates a web request context for the specified host name, port, and request path.
    /// </summary>
    /// <param name="hostName">The host name of the web request.</param>
    /// <param name="port">The port of the web request.</param>
    /// <param name="requestPath">The request path of the web request. It may contain a query. A missing leading <c>/</c> is added.</param>
    /// <returns>The created web request context.</returns>
    internal static WebContext CreateRequest(string hostName, int port, string requestPath)
    {
        if (string.IsNullOrEmpty(requestPath))
        {
            requestPath = "/";
        }
        else if (!requestPath.StartsWith('/'))
        {
            requestPath = $"/{requestPath}";
        }

        var context = new WebContext()
        {
            HostName = hostName,
            Port = port,
            RequestTarget = requestPath,
        };

       return context;
    }

    /// <summary>
    /// Checks if the web request contains a specific header with a specific value.
    /// </summary>
    /// <param name="name">The name of the header.</param>
    /// <param name="value">The value of the header. If <c>null</c>, only the header name is checked.</param>
    /// <returns><c>true</c> if the web request contains the specified header with the specified value; otherwise, <c>false</c>.</returns>
    internal bool ContainsHeader(string name, string? value = null)
    {
        string? headerValue = Headers[name];
        return headerValue != null && (value == null || headerValue.Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Gets a value indicating whether the web request is a WebSocket request.
    /// </summary>
    /// <remarks>
    /// Both <c>Connection: Upgrade</c> and <c>Upgrade: websocket</c> are required.
    /// </remarks>
    public bool IsWebSocketRequest =>
        GetAllHeaderValues("Connection").Any(value => string.Equals(value, "Upgrade", StringComparison.OrdinalIgnoreCase)) &&
        GetAllHeaderValues("Upgrade").Any(value => string.Equals(value, "websocket", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Gets all values of the specified header. 
    /// </summary>
    /// <remarks>
    /// If the header value is comma-separated, it is split into separate values.
    /// </remarks>
    /// <param name="headerName">The name of the header.</param>
    /// <returns>All values of the specified header.</returns>
    internal IEnumerable<string> GetAllHeaderValues(string headerName)
    {
        var values = Headers.GetValues(headerName);
        if (values == null)
        {
            yield break;
        }
        foreach (var value in values)
        {
            foreach (var subValue in value.Split(','))
            {
                yield return subValue.Trim();
            }
        }
    }

    /// <summary>
    /// Gets the concatenated headers of the web request.
    /// </summary>
    /// <remarks>
    /// Headers are concatenated with a comma and a space.
    /// </remarks>
    /// <param name="headerName">The name of the header.</param>
    /// <returns>A concatenated string of the header values if header exists; otherwise, <c>null</c>.</returns>
    internal string? GetConcatenatedHeaders(string headerName)
    {
        var values = Headers.GetValues(headerName);
        if (values == null)
        {
            return null;
        }
        return string.Join(", ", values);
    }

    /// <summary>
    /// Gets the status line of the web request.
    /// </summary>
    public string StatusLine
    {
        get
        {
            string[] lines = GetContentLines();
            if (lines.Length == 0) throw new WebSocketUpgradeException("Status line is missing");
            return lines[0];
        }
    }

    /// <summary>
    /// Gets the request line of the web request.
    /// </summary>
    public string RequestLine
    {
        get
        {
            string[] lines = GetContentLines();
            if (lines.Length == 0) throw new WebSocketUpgradeException("Request line is missing");
            return lines[0];
        }
    }

    /// <summary>
    /// Gets the raw content the context was created from.
    /// </summary>
    internal string RawContent => _content;

    /// <summary>
    /// Gets a value indicating whether the Content is empty.
    /// </summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(_content);

    /// <summary>
    /// Gets the status description of the web request.
    /// </summary>
    public string StatusDescription => GetStatusDescription(StatusCode);


    /// <summary>
    /// Gets the status description for the given status code.
    /// </summary>
    /// <param name="statusCode">The status code.</param>
    /// <returns>A string containing the status description.</returns>
    public static string GetStatusDescription(HttpStatusCode statusCode)
    {
        var enumName = Enum.GetName(statusCode) ?? throw new WebSocketUpgradeException("Status code is not a valid HttpStatusCode");
        return string.Join(" ", _splitByUppercaseRegex.Split(enumName));
    }

    /// <summary>
    /// Gets the content lines of the web request.
    /// </summary>
    /// <returns>The content lines.</returns>
    private string[] GetContentLines()
    {
        if (_content == null)
        {
            throw new WebSocketUpgradeException("Content is missing");
        }
        var lines = _content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return lines;
    }
}
