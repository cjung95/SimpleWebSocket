// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Contracts;
using Jung.SimpleWebSocket.Delegates;
using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Helpers;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.EventArguments;
using Jung.SimpleWebSocket.Utility;
using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace Jung.SimpleWebSocket.Flows
{
    /// <summary>
    /// A flow that handles the client connection.
    /// </summary>
    /// <remarks>
    /// Creates a new instance of the <see cref="ClientHandlingFlow"/> class.
    /// </remarks>
    /// <param name="client">The client to handle.</param>
    /// <param name="server">The server that handles the client.</param>
    /// <param name="options">The options of the server.</param>
    /// <param name="logger">The logger to log messages</param>
    /// <param name="cancellationToken">The cancellation token of the server.</param>
    internal class ClientHandlingFlow(SimpleWebSocketServer server, WebSocketServerClient client, SimpleWebSocketServerOptions options, ILogger? logger, CancellationToken cancellationToken)
    {
        /// <summary>
        /// Gets the client associated with the flow.
        /// </summary>
        internal WebSocketServerClient Client { get; set; } = client;

        /// <summary>
        /// Gets the request context of the client.
        /// </summary>
        internal WebContext? Request { get; set; } = null!;

        /// <summary>
        /// Gets the upgrade handler for the client.
        /// </summary>
        private WebSocketUpgradeHandler? _upgradeHandler = null;

        /// <summary>
        /// Gets the response context that is being use to response to the client.
        /// </summary>
        private WebContext? _responseContext = null;

        /// <summary>
        /// Represents an internal utility for raising asynchronous events.
        /// </summary>
        private readonly AsyncEventRaiser _asyncEventRaiser = new(logger);

        /// <summary>
        /// Gets the logger of the server.
        /// </summary>
        private readonly ILogger? _logger = logger;

        /// <summary>
        /// Gets the cancellation token of the server.
        /// </summary>
        private readonly CancellationToken _cancellationToken = cancellationToken;

        /// <summary>
        /// Loads the request context.
        /// </summary>
        internal async Task LoadRequestContext()
        {
            INetworkStream stream = Client.ClientConnection!.GetStream();
            _upgradeHandler = new WebSocketUpgradeHandler(stream);
            try
            {
                await WebSocketUpgradeHandler.RunWithHandshakeTimeoutAsync(options.HandshakeTimeout, _cancellationToken, async token =>
                {
                    if (options.Tls != null)
                    {
                        // TLS first, within the same handshake timeout. Everything after it (also the error answers) goes through the secured stream.
                        stream = await TlsHelper.AuthenticateAsServerAsync(stream, options.Tls, token).ConfigureAwait(false);
                        Client.UseTlsStream(stream);
                        _upgradeHandler = new WebSocketUpgradeHandler(stream);
                    }

                    Request = await _upgradeHandler.AwaitContextAsync(options.MaxHandshakeHeaderBytes, token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (HandshakeHeaderTooLargeException)
            {
                await TrySendHeaderTooLargeAsync().ConfigureAwait(false);
                throw;
            }

            // Answer a request that is not a valid WebSocket upgrade request with 400 before any handler is involved.
            try
            {
                WebSocketUpgradeHandler.ValidateWebSocketHeaders(Request!);
            }
            catch (WebSocketUpgradeException exception)
            {
                await TrySendErrorAsync(System.Net.HttpStatusCode.BadRequest, exception.Message).ConfigureAwait(false);
                throw;
            }

            // Answer a request from an origin that is not allowed with 403, also before any handler is involved.
            if (!IsOriginAllowed(Request!, options.AllowedOrigins))
            {
                var origin = Request!.Headers["Origin"];
                await TrySendErrorAsync(System.Net.HttpStatusCode.Forbidden, "The origin is not allowed.").ConfigureAwait(false);
                throw new WebSocketUpgradeException($"The upgrade request was rejected, because its origin '{origin?.ReplaceLineEndings(" ")}' is not allowed.");
            }
        }

        /// <summary>
        /// Checks the <c>Origin</c> header of a request against the allowed origins.
        /// </summary>
        /// <param name="request">The upgrade request.</param>
        /// <param name="allowedOrigins">The allowed origins. An empty list allows every origin.</param>
        /// <returns><c>true</c> if there is no restriction, the request has no <c>Origin</c> header (it does not come from a browser), or the
        /// header matches one of the allowed origins. The comparison ignores case and a trailing slash.</returns>
        internal static bool IsOriginAllowed(WebContext request, IEnumerable<string>? allowedOrigins)
        {
            if (allowedOrigins == null)
            {
                return true;
            }

            var allowed = allowedOrigins.Where(origin => !string.IsNullOrWhiteSpace(origin)).ToList();
            if (allowed.Count == 0)
            {
                return true;
            }

            var requestOrigin = request.Headers["Origin"];
            if (string.IsNullOrWhiteSpace(requestOrigin))
            {
                return true;
            }

            var normalized = NormalizeOrigin(requestOrigin);
            return allowed.Any(origin => string.Equals(NormalizeOrigin(origin), normalized, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeOrigin(string origin) => origin.Trim().TrimEnd('/');

        /// <summary>
        /// Tells the peer that its request is refused. Failures are ignored, because the connection is closed afterwards anyway.
        /// </summary>
        /// <param name="statusCode">The status code of the response.</param>
        /// <param name="reason">The reason that is sent as body.</param>
        private async Task TrySendErrorAsync(System.Net.HttpStatusCode statusCode, string reason)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                var response = new WebContext { StatusCode = statusCode, BodyContent = reason };
                await _upgradeHandler!.RejectWebSocketAsync(response, cts.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Could not send the {statusCode} response.", (int)statusCode);
            }
        }

        /// <summary>
        /// Tells the peer that its headers were too large. Failures are ignored, because the connection is closed afterwards anyway.
        /// </summary>
        private async Task TrySendHeaderTooLargeAsync()
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                var response = new WebContext { StatusCode = System.Net.HttpStatusCode.RequestHeaderFieldsTooLarge };
                await _upgradeHandler!.RejectWebSocketAsync(response, cts.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Could not send the 431 response.");
            }
        }

        /// <summary>
        /// Accepts the web socket connection.
        /// </summary>
        /// <param name="subProtocol">The subprotocol to accept, or <c>null</c> to accept none.</param>
        internal async Task AcceptWebSocketAsync(string? subProtocol = null)
        {
            // Check if the response context are initialized
            ThrowForResponseContextNotInitialized(_responseContext);

            // The client is accepted
            await _upgradeHandler!.AcceptWebSocketAsync(Request!, _responseContext, subProtocol, _cancellationToken).ConfigureAwait(false);

            // Use the web socket for the client
            Client.UseWebSocket(_upgradeHandler.CreateWebSocket(isServer: true, options));
            Cleanup();
        }

        /// <summary>
        /// Rejects the web socket connection.
        /// </summary>
        /// <param name="responseContext">The response context to send to the client.</param>
        internal async Task RejectWebSocketAsync(WebContext responseContext)
        {
            // If the status code is SwitchingProtocols, change it to BadRequest
            if (responseContext.StatusCode == System.Net.HttpStatusCode.SwitchingProtocols)
            {
                // If we would send a SwitchingProtocols status code, the client would expect a WebSocket connection.
                // We want to reject the connection, so we send a BadRequest status code.
                // We could get here if the user sets the status code to SwitchingProtocols in the upgrade event.
                responseContext.StatusCode = System.Net.HttpStatusCode.BadRequest;
            }

            // Reject the client
            await _upgradeHandler!.RejectWebSocketAsync(responseContext, _cancellationToken).ConfigureAwait(false);
            Cleanup();
        }

        /// <summary>
        /// Removes the client from the active clients and releases its connection.
        /// </summary>
        /// <remarks>
        /// This runs whenever the handling of a connection ends, whoever ended it. It is safe to call for a client that never made it into
        /// the active clients, for example a rejected one. It never removes a different client that has the same id.
        /// </remarks>
        internal void RemoveAndDisposeClient()
        {
            server.RemoveClient(Client);
            Client.Dispose();

            _logger?.LogDebug("Client {clientId} is removed.", Client.Id);
        }

        /// <summary>
        /// Raises the upgrade event.
        /// </summary>
        /// <param name="clientUpgradeRequestReceivedAsync">The event handler for the upgrade request.</param>
        /// <returns>The event arguments of the upgrade request.</returns>
        internal async Task<ClientUpgradeRequestReceivedArgs> RaiseUpgradeEventAsync(AsyncEventHandler<ClientUpgradeRequestReceivedArgs>? clientUpgradeRequestReceivedAsync)
        {
            var eventArgs = new ClientUpgradeRequestReceivedArgs(Client, Request!, _logger);
            await _asyncEventRaiser.RaiseAsync(clientUpgradeRequestReceivedAsync, server, eventArgs, _cancellationToken).ConfigureAwait(false);
            _responseContext = eventArgs.ResponseContext;
            return eventArgs;
        }

        /// <summary>
        /// Gives the client the id chosen in the upgrade event and adds it to the active clients.
        /// </summary>
        /// <remarks>
        /// This happens before the upgrade response is sent, so a duplicate id can still be answered with an HTTP error.
        /// </remarks>
        /// <param name="clientId">The id the client should get.</param>
        /// <returns><c>true</c> if the client was added to the active clients. <c>false</c> if another client already uses the id.</returns>
        internal bool TryReserveClientId(string clientId)
        {
            if (!string.Equals(Client.Id, clientId, StringComparison.Ordinal))
            {
                Client.UpdateId(clientId);
            }
            return server.TryAddClient(Client);
        }

        /// <summary>
        /// Rejects the upgrade request with <c>409 Conflict</c>, because another client already uses the requested id.
        /// </summary>
        internal Task RejectDuplicateClientIdAsync()
        {
            var response = new WebContext
            {
                StatusCode = System.Net.HttpStatusCode.Conflict,
                BodyContent = "A client with this id is already connected."
            };
            return RejectWebSocketAsync(response);
        }

        /// <summary>
        /// Answers a connection that exceeds <see cref="Models.SimpleWebSocketServerOptions.MaxConnections"/> with <c>503 Service Unavailable</c>.
        /// </summary>
        /// <remarks>
        /// The request is not parsed. It is read and discarded for a short time, so closing the socket does not reset the connection
        /// before the peer has read the response. Failures are ignored, because the connection is closed afterwards anyway.
        /// </remarks>
        /// <param name="connection">The connection to answer.</param>
        /// <param name="logger">The logger to log messages.</param>
        /// <param name="cancellationToken">The cancellation token of the server.</param>
        internal static async Task RejectConnectionLimitAsync(ITcpClient connection, ILogger? logger, CancellationToken cancellationToken)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(1));

                var stream = connection.GetStream();
                var response = new WebContext
                {
                    StatusCode = System.Net.HttpStatusCode.ServiceUnavailable,
                    BodyContent = "The server has reached its maximum number of connections."
                };
                await new WebSocketUpgradeHandler(stream).RejectWebSocketAsync(response, cts.Token).ConfigureAwait(false);

                // Read what the peer sent, until it closes the connection or the time is up.
                var discard = new byte[1024];
                var discarded = 0;
                while (discarded < 16 * 1024)
                {
                    var read = await stream.ReadAsync(discard, cts.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    discarded += read;
                }
            }
            catch (Exception exception)
            {
                logger?.LogDebug(exception, "Could not complete the 503 response.");
            }
            finally
            {
                connection.Dispose();
            }
        }

        /// <summary>
        /// Throws an exception if the response context is not initialized.
        /// </summary>
        /// <param name="responseContext">The response context to check.</param>
        /// <exception cref="InvalidOperationException"></exception>
        private static void ThrowForResponseContextNotInitialized([NotNull] WebContext? responseContext)
        {
            if (responseContext is null)
            {
                throw new InvalidOperationException("The response context is not initialized.");
            }
        }

        /// <summary>
        /// Releases resources that are no longer required.
        /// </summary>
        private void Cleanup()
        {
            _upgradeHandler = null;
            _responseContext = null;
            Request = null;
        }
    }
}
