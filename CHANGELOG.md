# Changelog

All notable changes to Jung.SimpleWebSocket are listed here.

## 3.0.0 (unreleased)

The package was never published before, so this release has no migration path from an earlier public version. The list is for everyone who used a pre-release build from this repository.

### Breaking changes

**Platform and packaging**
- Targets `net10.0` only (`net8.0` is dropped).
- The library depends on `Microsoft.Extensions.Logging.Abstractions` and `Microsoft.Extensions.Options` instead of `Microsoft.Extensions.Logging`.

**Public API**
- `SimpleWebSocketServer`, `SimpleWebSocketClient` and `WebSocketServerClient` are `sealed`.
- The `protected` fields (`_cancellationTokenSource`, `_options`, `_logger`, `_baseDisposed`, `_disposed`, `_disposing`) are no longer visible outside the library.
- `WebSocketServerClient.SendMessageAsync` is now `SendTextMessageAsync`, like on `SimpleWebSocketClient`.
- `CancellationToken? cancellationToken = null` parameters are now `CancellationToken cancellationToken = default`.
- `IWebSocketClient` and `IWebSocketServer` also implement `IAsyncDisposable`. Custom implementations must add `DisposeAsync`.
- `WebSocketServerClient.FirstSeen` and `LastConnectionTimestamp` are removed. They were never set for a real connection. Use the new `ConnectedAt` (UTC).
- All event-argument types in `Models.EventArguments` are `sealed`.
- `ClientNotFoundException` and `ClientIdAlreadyExistsException` derive from `WebSocketServerException`, and `WebSocketConnectionException` derives from `SimpleWebSocketException`. A `catch (Exception)` still works; a `catch` for a base type may now catch more.
- `SimpleWebSocketServer.GetClientById` throws `ClientNotFoundException` (a `WebSocketServerException`) for an unknown id.

**Behavior**
- Events of one connection are raised in order, one after another, and the disconnect event is always the last. A full event queue (`EventQueueCapacity`, default 100) pauses reading. Handlers that relied on running in parallel must be changed.
- Client ids are any non-empty string, not only GUIDs. `ChangeClientId` validates before it changes anything. `WebSocketServerClient.Properties` is a `ConcurrentDictionary<string, object>`.
- A duplicate client id is answered with `409 Conflict` before the upgrade, instead of upgrading and then dropping the connection.
- The server rejects requests that are not a valid WebSocket upgrade (method, version, `Connection`, `Upgrade`, `Sec-WebSocket-Key`) with `400`, and handshake headers over `MaxHandshakeHeaderBytes` with `431`. A request from an origin not in `AllowedOrigins` gets `403`. A connection over `MaxConnections` gets `503`.
- A subprotocol is only selected when the upgrade event sets `SubProtocol`. By default no `Sec-WebSocket-Protocol` header is sent.
- `AutoDeleteTempFiles` defaults to `true`, and `TempFilesPath` is honored. The consumer of `BinaryMessageSaved` must call `CompleteProcessingAsync`.
- A close that is not answered within `CloseTimeout` (default 5 seconds) aborts the connection and returns normally instead of waiting forever.
- Debug logging no longer includes message contents, only their length.

### Added
- TLS (`wss://`): the options `SimpleWebSocketServerOptions.Tls` and `SimpleWebSocketClientOptions.Tls`, `SimpleWebSocketClientOptions.FromUri` and `WebSocketServerClient.RemoteCertificate`.
- Options: `MaxHandshakeHeaderBytes`, `HandshakeTimeout`, `ConnectTimeout`, `KeepAliveInterval`, `KeepAliveTimeout`, `CloseTimeout`, `EventQueueCapacity`, `MaxConnections` and `AllowedOrigins`.
- Dead-peer detection through keep-alive pings; the disconnect event reports `DisconnectOrigin.Remote`.
- `ClientUpgradeRequestReceivedArgs.ClientId`, `SubProtocol` and `RequestedSubProtocols`; `WebContext.RequestPath` and `Query` are separate.
- `await using` support for client and server (`DisposeAsync`).
- `WebSocketServerClient.ConnectedAt`.
- Example projects `TlsServerExample` and `TlsClientExample`, and `examples/BrowserCheck/index.html` to try a server from a browser over `ws://` and `wss://`.

### Fixed
- The handshake reader reads until the end of the headers, keeps bytes that follow them (a first frame in the same packet), and has a size limit and a timeout.
- Strict parsing: IPv6 `Host` headers, query strings in the request path, status code instead of reason phrase, random `Sec-WebSocket-Key`, `Content-Length` as byte count, and CR/LF in response headers are rejected.
- Sends are serialized, so the frames of `SendFileAsync` are never interleaved with other messages.
- The server always disposes a connection when it ends, and shuts all clients down in parallel. The accept loop backs off after errors.
- A reconnecting client can no longer be cancelled or disposed by the end of its previous connection.
- Temp files of unfinished or unobserved binary messages are removed.
- Messages without payload (an empty text or binary message) are delivered. They were dropped without an event (found by the Autobahn TestSuite).
- A local close (`DisconnectAsync`, `CloseClientConnectionAsync`) no longer fails with `Aborted` when it races with a message in flight. The receive loop used to end as soon as the close frame was sent, release the connection, and make the pending close fail, which happened mostly when a message was sent right before the disconnect.
