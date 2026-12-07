// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Microsoft.Extensions.Logging;

namespace Jung.SimpleWebSocket.Models.EventArguments;

/// <summary>
/// Represents the arguments of the event when a upgrade request is received from a client.
/// </summary>
/// <param name="Client">The client that is sending the upgrade request.</param>
/// <param name="WebContext">The context of the request.</param>
/// <param name="Logger">The current Logger.</param>
public sealed record ClientUpgradeRequestReceivedArgs(WebSocketServerClient Client, WebContext WebContext, ILogger? Logger)
{
    private WebContext? _responseContext;
    private string _clientId = Client.Id;

    /// <summary>
    /// Gets or sets the id the client gets when the request is accepted. It defaults to the generated id of <see cref="Client"/>.
    /// </summary>
    /// <remarks>
    /// Any string that is not empty or white space can be used, for example a user name. The id is applied and reserved before the
    /// upgrade response is sent. If another client already uses it, the request is answered with <c>409 Conflict</c> and no
    /// connection is established. Setting an invalid id throws an <see cref="ArgumentException"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">The value is <c>null</c>, empty or consists only of white space.</exception>
    public string ClientId
    {
        get => _clientId;
        set
        {
            WebSocketServerClient.ValidateId(value, nameof(value));
            _clientId = value;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the upgrade request should be Accepted. Default is true.
    /// </summary>
    public bool AcceptRequest { get; set; } = true;

    /// <summary>
    /// Gets the subprotocols the client offered in its <c>Sec-WebSocket-Protocol</c> header, in the order of the client's preference.
    /// The list is empty if the client offered none.
    /// </summary>
    public IReadOnlyList<string> RequestedSubProtocols => WebContext.GetAllHeaderValues("Sec-WebSocket-Protocol")
        .Where(protocol => protocol.Length > 0)
        .ToList();

    /// <summary>
    /// Gets or sets the subprotocol the server selects for the connection. It must be one of <see cref="RequestedSubProtocols"/>.
    /// If it is <c>null</c> (the default), no subprotocol is selected and no <c>Sec-WebSocket-Protocol</c> header is sent.
    /// </summary>
    public string? SubProtocol { get; set; }

    /// <summary>
    /// The context that is being use to response to the client.
    /// </summary>
    public WebContext ResponseContext { get => _responseContext ??= new WebContext(); }
}
