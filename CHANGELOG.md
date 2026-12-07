# Changelog

All notable changes to Jung.SimpleWebSocket are listed here.

## 3.0.0

The last release on NuGet before this one is 2.0.2. The pre-release builds of 3.0.0 from this repository were never published. All changes below are relative to 2.0.2.

### Breaking changes

**Platform and packaging**
- Targets `net10.0` only (`net8.0` is dropped).
- The library depends on `Microsoft.Extensions.Logging.Abstractions` and `Microsoft.Extensions.Options` instead of `Microsoft.Extensions.Logging`.

**Creating a client or a server**
- `new SimpleWebSocketClient(hostName, port, requestPath, logger)` is now `new SimpleWebSocketClient(SimpleWebSocketClientOptions options, ILogger<SimpleWebSocketClient>? logger = null)`. Set `HostName` (or `IPAddress`), `Port` and `RequestPath` on the options, or use `SimpleWebSocketClientOptions.FromUri("ws://host:port/path")`.
- `new SimpleWebSocketServer(localIpAddress, port, logger)` is now `new SimpleWebSocketServer(SimpleWebSocketServerOptions options, ILogger<SimpleWebSocketServer>? logger = null)`. Set `LocalIpAddress` and `Port` on the options.
- Both classes also have a constructor that takes `IOptions<...>` for dependency injection. The logger is optional and typed (`ILogger<T>` instead of `ILogger`).
- `SimpleWebSocketClient.HostName` and `IWebSocketClient.HostName` are now `Host`.

**Public API**
- `SimpleWebSocketServer`, `SimpleWebSocketClient` and `WebSocketServerClient` are `sealed`. All event-argument types in `Models.EventArguments` are `sealed` too.
- `WebSocketServerClient` moved from the namespace `Jung.SimpleWebSocket.Models` to `Jung.SimpleWebSocket`. Update your `using` directives.
- `SimpleWebSocketClient.SendMessageAsync` is now `SendTextMessageAsync`.
- `SimpleWebSocketServer.SendMessageAsync(clientId, message)` is removed. Use `server.GetClientById(clientId).SendTextMessageAsync(message)`.
- `SimpleWebSocketServer.ShutdownServer` is now `ShutdownServerAsync`. It takes an optional close status and description.
- `CancellationToken? cancellationToken = null` parameters are now `CancellationToken cancellationToken = default`.
- The delegate types in `Jung.SimpleWebSocket.Delegates` (`MessageReceivedEventHandler`, `ClientConnectedEventHandler` and the others) are removed. All events are `EventHandler<TArgs>`. Lambdas and methods with the signature `(object sender, TArgs e)` keep compiling. Only code that names the old delegate types must change. The namespace now contains only `AsyncEventHandler<T>`.
- `ClientDisconnectedArgs.ClientId` is replaced by `ClientDisconnectedArgs.Client` (the `WebSocketServerClient`). Use `e.Client.Id`.
- `IWebSocketClient` and `IWebSocketServer` also implement `IAsyncDisposable` and have new members (see "Added"). Custom implementations must add them.
- `WebSocketServerClient.FirstSeen` and `LastConnectionTimestamp` are removed. They were never set for a real connection. Use the new `ConnectedAt` (UTC).
- `SimpleWebSocketServer.GetClientById` throws `ClientNotFoundException` for an unknown id. It derives from `WebSocketServerException`, so an existing `catch (WebSocketServerException)` still works.

**Behavior**
- Events of one connection are raised in order, one after another, and the disconnect event is always the last. In 2.0.2 every event ran in its own `Task.Run`, so handlers ran in parallel and in any order. A full event queue (`EventQueueCapacity`, default 100) pauses reading. A handler must not block synchronously on a disconnect or close of the same connection.
- Messages are limited: `MaxMessageBytes` (default 50 MB) and `MaxTextBytes` (default 10 MB). A longer message closes the connection with `MessageTooBig`. 2.0.2 collected messages of any size in memory.
- Client ids may be any non-empty string, not only GUIDs. The default id is still a generated GUID.
- A duplicate client id is answered with `409 Conflict` before the upgrade.
- The server rejects requests that are not a valid WebSocket upgrade (method, version, `Connection`, `Upgrade`, `Sec-WebSocket-Key`) with `400`, and handshake headers over `MaxHandshakeHeaderBytes` with `431`. A request from an origin not in `AllowedOrigins` gets `403`. A connection over `MaxConnections` gets `503`.
- A subprotocol is only selected when the upgrade event sets `SubProtocol`. By default no `Sec-WebSocket-Protocol` header is sent.
- A close that is not answered within `CloseTimeout` (default 5 seconds) aborts the connection and returns normally instead of waiting forever.
- Debug logging no longer includes message contents, only their length.

### Added
- TLS (`wss://`): the options `SimpleWebSocketServerOptions.Tls` and `SimpleWebSocketClientOptions.Tls`, `SimpleWebSocketClientOptions.FromUri` and `WebSocketServerClient.RemoteCertificate`.
- `SimpleWebSocketClientOptions` and `SimpleWebSocketServerOptions` with the options `MessageProcessingMode`, `ChunkSize`, `MaxMessageBytes`, `MaxTextBytes`, `MaxHandshakeHeaderBytes`, `HandshakeTimeout`, `ConnectTimeout`, `KeepAliveInterval`, `KeepAliveTimeout`, `CloseTimeout`, `EventQueueCapacity`, `MaxConnections`, `AllowedOrigins`, `TempFilesPath`, `AutoDeleteTempFiles` and buffer sizes. The README lists all of them with their defaults.
- Binary messages: `SendBinaryDataAsync` and `SendFileAsync` on the client and on `WebSocketServerClient`. A receiver can accumulate binary messages in memory (`BinaryMessageReceived`, the default) or stream them to a temp file (`BinaryMessageSaved`). The consumer of `BinaryMessageSaved` must call `CompleteProcessingAsync`. With `AutoDeleteTempFiles` (default `true`) the file is then deleted. Temp files of messages that were not delivered are removed by the library.
- Dead-peer detection through keep-alive pings; the disconnect event reports `DisconnectOrigin.Remote`. `DisconnectOrigin` (`Local`, `Remote`, `ProtocolError`, `ApplicationError`, `Unknown`) is exposed on the client and on `WebSocketServerClient`.
- Handshake events: `ClientUpgradeRequestReceivedAsync` on the server and `SendingUpgradeRequestAsync` on the client. The server event can read the request, set `ClientId` and `SubProtocol` (one of `RequestedSubProtocols`) or reject the connection with `AcceptRequest = false`. `WebContext.RequestPath` and `Query` are separate.
- Server: `TryGetClientById`, `ChangeClientId`, `CloseClientConnectionAsync`, `IsStarted`, and `WebSocketServerClient.Properties` (a `ConcurrentDictionary<string, object>` for your own data per client).
- `await using` support for client and server (`DisposeAsync`), and `WebSocketServerClient.ConnectedAt`.
- New exceptions: `ClientNotFoundException`, `ClientIdAlreadyExistsException` (both derive from `WebSocketServerException`), `WebSocketConnectionException` (connect failed or timed out, derives from `SimpleWebSocketException`) and `HandshakeHeaderTooLargeException`.
- Example projects `TlsServerExample` and `TlsClientExample`, and `examples/BrowserCheck/index.html` to try a server from a browser over `ws://` and `wss://`.

### Fixed
- The client delivered every received chunk of up to 4 KB as its own message. A larger text or binary message arrived as several events. It is now assembled and delivered once.
- A client could not disconnect twice, for example after a reconnect. The "is disconnecting" flag was never reset, so the second `DisconnectAsync` threw and the disconnect event stayed suppressed.
- The handshake reader reads until the end of the headers, keeps bytes that follow them (a first frame in the same packet), and has a size limit and a timeout. 2.0.2 read only while data was immediately available, so headers split across packets failed.
- Strict parsing: IPv6 `Host` headers, query strings in the request path, status code instead of reason phrase, random `Sec-WebSocket-Key`, `Content-Length` as byte count, and CR/LF in response headers are rejected.
- Sends are serialized, so concurrent sends from several threads are safe and the frames of `SendFileAsync` are never interleaved with other messages.
- The server shuts all clients down in parallel, and the accept loop backs off after errors.
