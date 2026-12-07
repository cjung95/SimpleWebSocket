# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project

Jung.SimpleWebSocket is a .NET 10 library (published as a NuGet package) for WebSocket clients and servers. It does the HTTP upgrade handshake itself on top of `TcpListener`/`TcpClient`, so it does not need `HttpListener`, an HTTP server, or admin rights. It then hands the stream to `System.Net.WebSockets.WebSocket` for framing.

## Commands

CI (`.github/workflows/dotnet.yml`) runs restore, build and test on .NET 10:

```bash
dotnet restore
dotnet build --no-restore
dotnet test --no-build --verbosity normal

# Run a single test class or test (NUnit)
dotnet test tests/Jung.SimpleWebSocket.UnitTests --filter "FullyQualifiedName~WebContextTest"
dotnet test tests/Jung.SimpleWebSocket.UnitTests --filter "Name=ChangeClientId_UserIdUnique_ShouldUpdateId"

# Interactive integration tests (console app; prompts for which procedure to run)
dotnet run --project tests/Jung.SimpleWebSocket.IntegrationTests
```

- The library project has `GeneratePackageOnBuild=true` and `GenerateDocumentationFile=true`. Every build produces a `.nupkg`, and a public member without an XML doc comment causes a build warning. Every public and internal member has `///` docs; keep it that way.
- Unit tests use NUnit and Moq. Some tests in `SimpleWebSocketTest.cs` start a real server on a free port (port 0; read the bound port back from `SimpleWebSocketServer.Port`), so they do not conflict.
- `tests/Jung.SimpleWebSocket.IntegrationTests` is an `Exe`, not a test project, so `dotnet test` does not run it. To add a procedure, create a subclass of `BaseTest` with `[TestInformation(...)]` (it is found by reflection) and register it in the DI container in `Program.cs`.
- The `Jung.SimpleWebSocket/` and `Jung.SimpleWebSocketTest/` folders at the repo root contain only `bin/obj` leftovers and can be ignored.

## Architecture

All library code is in `src/Jung.SimpleWebSocket/`.

**Class hierarchy.** `SimpleWebSocketBase` (abstract) holds the shared receive loop (`ProcessWebSocketMessagesAsync`), send helpers (`SendDataAsync`, `SendFileAsync`) and dispose logic. It has two subclasses:
- `SimpleWebSocketClient`: the public client. It performs the client-side upgrade handshake.
- `WebSocketServerClient`: one connected peer on the server side. Each one is created by `SimpleWebSocketServer`, which is *not* a `SimpleWebSocketBase` subclass. The server keeps peers in `ActiveClients` (a `ConcurrentDictionary` keyed by client id). Every change that touches more than one entry goes through `_clientsLock`: `TryAddClient`, `RemoveClient` (removes only if the entry is *this* client, so a rejected client with a duplicate id can never remove the registered one) and `ChangeClientId` (adds the new id first, then removes the old one, so a failure never loses the client). Ids are any non-empty string (`WebSocketServerClient.ValidateId`).

**Message flow (receive path).** The base receive loop never raises public events directly. Instead:
1. The loop reads frames in chunks of `ChunkSize`. It enforces `MaxMessageBytes` and `MaxTextBytes`, closing with `MessageTooBig` when a limit is exceeded.
2. Text is decoded inline. For each binary message, `BinaryMessageProcessorFactory` creates an `IBinaryMessageProcessor` based on `BinaryMessageProcessingMode`:
   - `AccumulateBinaryInMemoryProcessor` produces a `BinaryReceivedMessage`.
   - `StreamBinaryToFileProcessor` writes to a temp file in `TempFilesPath` (created if missing) and produces a `BinaryMessageSavedMessage` with two callbacks: `Cleanup` (for the consumer's `CompleteProcessingAsync`: closes the stream, and with `AutoDeleteTempFiles`, which defaults to `true`, deletes the file) and `Discard` (closes and always deletes). The consumer of `BinaryMessageSaved` must call `CompleteProcessingAsync`.
3. Results are sent as internal `MessageBase` records (`Models/Messages/`) through `IMessageDispatcher.DispatchAsync(sender, message, token)`.
4. The owner registers a handler per message type (`RegisterHandler<T>`) in its constructor. The client's handlers raise its own events. The server shares a **single dispatcher across all its `WebSocketServerClient`s**; its handlers map the sender to a client id and raise the `Client*Args` events.

**Temp file ownership.** The processor owns the file until `CompleteMessageAsync` has dispatched it. `IBinaryMessageProcessor.AbortAsync` (idempotent, never throws) removes an unfinished file; the receive loop's `finally` calls it for a message that was not completed (limit exceeded, connection lost, cancelled). Once handed over, the consumer owns the file. An event that has no subscriber (`AsyncEventRaiser.RaiseOrDiscard`) or that could not be queued (`EnqueueEventAsync`'s `onDropped`, used when the queue is completed) calls `Discard` instead, so no file is left behind. Any new event whose args carry a resource needs the same two paths.

To add a new kind of incoming event, you need four pieces: a `MessageBase` subclass, a dispatch call in the base or a processor, a handler registration in both the client and the server, and the matching `EventArgs`. `MessageDispatcher` calls `Debug.Fail` when a message type has no handler.

**Events.** Ordinary events (`EventHandler<T>`) are delivered in order. Each connection owns a `ConnectionEventQueue` (created in `UseWebSocket`) with a single consumer task. The dispatcher handlers only enqueue (`EnqueueEventAsync` on the *sender*, which matters because the server shares one dispatcher), and the consumer raises the event through `AsyncEventRaiser.Raise`. A full queue (`EventQueueCapacity`, default 100) makes the receive loop wait, so a slow handler slows reading instead of piling up work. When the loop ends, the queue is put in closing mode (no capacity limit), `Disconnected`/`ClientDisconnected` is queued as the last item, and the queue is completed and drained. `ClientConnected` is queued before the receive loop starts. Sends are serialised by a lock in `SimpleWebSocketBase`; `SendFileAsync` holds it for all of its frames. `ClientUpgradeRequestReceivedAsync` is the exception: it is an `AsyncEventHandler<T>` that is awaited during the handshake. Handlers can inspect the request, change the client id or response, or reject the connection by setting `AcceptRequest = false`. They can also pick a subprotocol with `SubProtocol` (one of `RequestedSubProtocols`); by default none is selected and no `Sec-WebSocket-Protocol` header is sent. The server validates the request (GET, HTTP/1.1, `Connection: Upgrade` and `Upgrade: websocket`, a valid `Sec-WebSocket-Key`) right after reading it and answers 400 before the event is raised.

**Client connection lifecycle.** `SimpleWebSocketClient` keeps the resources of one connection (TCP client, stream, WebSocket, CTS, receive task) in a private `ClientConnection`. The receive task captures its own instance and releases only that one, so a finished old loop can never cancel or dispose a newer connection. `ConnectAsync` first cancels the previous connection and awaits its receive task (so the old loop's last events still go to the old event queue), rejects a second concurrent call, and applies `ConnectTimeout` (TCP connect only; the handshake has `HandshakeTimeout`). `IsConnected` is `WebSocket.State == Open`. `ProcessWebSocketMessagesAsync` reads from the WebSocket it captured at its start, not from the `WebSocket` property. `DisconnectAsync` resets its `_clientIsDisconnecting` flag in `finally`, and a failed close resets `DisconnectOrigin` from `Local` so the disconnected event is not suppressed.

**Server connection lifecycle.** `SimpleWebSocketServer.HandleClientAsync` uses `Flows/ClientHandlingFlow`. The steps are: load the request context (`WebSocketUpgradeHandler` parses the HTTP request into a `WebContext`), raise the upgrade event, apply `ClientUpgradeRequestReceivedArgs.ClientId` and add the client to `ActiveClients` (`TryReserveClientId`), accept, then run the receive loop until disconnect. The id is reserved *before* the 101 response, so a duplicate id is answered with `409 Conflict` instead of upgrading and then dropping the connection; this also makes concurrent requests with the same id race-free. The `finally` of `HandleClientAsync` always removes and disposes the client (`RemoveAndDisposeClient`), whoever ended the connection.

**Accept loop and limits.** `AcceptClientsAsync` waits with an exponential delay (100 ms up to 5 s) after consecutive accept errors, so it cannot spin. `MaxConnections` (0 = no limit) counts every accepted connection from accept until `HandleClientAsync` ends, including ones still in the handshake; a connection over the limit gets a `503` from `ClientHandlingFlow.RejectConnectionLimitAsync`. `ShutdownServerAsync` closes and disposes all clients in parallel (`Task.WhenAll`); each close is bounded by `CloseTimeout`.

**Timeouts and dead peers.** `WebSocketHelper.CreateFromStream` uses `WebSocketCreationOptions` with `KeepAliveInterval` (default 30 s) and `KeepAliveTimeout` (default 20 s) from `SimpleWebSocketBaseOptions`. `CloseTimeout` (default 5 s) applies to every `CloseAsync` through `SimpleWebSocketBase.CloseWebSocketAsync`: `DisconnectAsync`, `WebSocketServerClient.CloseConnectionAsync` (used by `CloseClientConnectionAsync` and the shutdown), the `MessageTooBig` closes and the answer to a remote close in the receive loop. On timeout it calls `IWebSocket.Abort` and returns `false` instead of throwing; the receive loop then ends and the owner releases the connection. A keep-alive timeout reaches the receive loop as an `OperationCanceledException("Aborted")` (the reason is in the inner exceptions) while our token is not cancelled and the state is `Aborted`; the loop turns it into `DisconnectOrigin.Remote`. `DisconnectOrigin` is stored as an `int` and only changed through `Volatile`/`Interlocked`; the receive loop uses `SetDisconnectOriginUnlessLocal`, so the failures that follow a local close never replace `Local`. `SimpleWebSocketServerOptions.AllowedOrigins` is checked in `ClientHandlingFlow.LoadRequestContext` after the header validation and before the upgrade event (403; a missing `Origin` header is allowed).

**TLS (wss://).** The server option `Tls` (`SslServerAuthenticationOptions?`) and the client option `Tls` (`SslClientAuthenticationOptions?`) switch on `wss://`; `null` means plain `ws://`. The wrap happens inside `HandshakeTimeout`, before the HTTP reader exists: `ClientHandlingFlow.LoadRequestContext` runs `TlsHelper.AuthenticateAsServerAsync` and then creates the `WebSocketUpgradeHandler` on the secured stream (so even the 400/403 answers are encrypted); the client does the same in `SimpleWebSocketClient.HandleWebSocketInitiation` with `TlsHelper.AuthenticateAsClientAsync`, using a copy of the options from `TlsHelper.CreateClientOptions` (the user's object is never changed; `TargetHost` defaults to `Host`). `TlsHelper` turns `AuthenticationException`/`IOException` into `WebSocketUpgradeException` and disposes the `SslStream` on every failure. `StreamWrapper(Stream)` implements `INetworkStream` for any stream; `TcpClientWrapper.GetStream` returns one for the `NetworkStream`, and `TlsStreamWrapper` (a `StreamWrapper` over an `SslStream`) adds `RemoteCertificate`, which `WebSocketServerClient.RemoteCertificate` exposes. `WebSocketServerClient.UseTlsStream` remembers the secured stream, so disposing the client releases it. Disposing the TLS stream also closes the stream below it. A server over `MaxConnections` with `Tls` set just closes the connection (no TLS handshake, no `503`). `SimpleWebSocketClientOptions.FromUri` builds options from a `ws://`/`wss://` address (`wss` sets default `Tls`). Tests are in `TlsTests.cs` with `TestCertificates.cs` (self-signed certificates; the PFX export and reload is needed because SChannel cannot use an ephemeral key as server credential). `examples/TlsServerExample` and `examples/TlsClientExample` show a server certificate from a PFX or a self-signed one, and a client that pins the certificate instead of accepting everything.

**Disconnect semantics.** `DisconnectOrigin` (Local / Remote / ProtocolError / ApplicationError / Unknown) records who ended the connection. A `ConnectionClosedMessage` and the server-side cleanup happen only when the origin is not `Local`; a locally started close does not raise a disconnected event.

**Testability.** `TcpListener`, `TcpClient`, `NetworkStream` and `WebSocket` are wrapped behind interfaces in `Contracts/` (implementations in `Wrappers/`). Internal constructors accept these interfaces and an `IMessageDispatcher`. `AssemblyInfo.cs` uses `InternalsVisibleTo` to expose internals to the unit tests and to Moq (`DynamicProxyGenAssembly2`).

**Conventions.** Disposed, started and shutting-down state uses `int` flags with `Interlocked.Exchange` (0/1), not `bool`. Library awaits use `ConfigureAwait(false)`. Each `.cs` file starts with the two-line MIT header comment. Errors are wrapped in the custom exceptions in `Exceptions/`.

## Docs

There are two READMEs. The root `README.md` is for the GitHub repo. `src/Jung.SimpleWebSocket/docs/README.md` is packed into the NuGet package. When you change usage documentation, update both. The `examples/` projects (basic client/server, user handling, large file transfer, TLS) are the reference for public API usage.
