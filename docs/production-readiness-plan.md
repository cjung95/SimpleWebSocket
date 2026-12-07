# Production-readiness plan for Jung.SimpleWebSocket

## Context

A review of the library found that it is not ready for production. Framing is handled well by `System.Net.WebSockets`, but the code the library writes itself has defects: the HTTP handshake, resource lifetimes, event delivery, temp files, missing timeouts and limits, and no TLS. This plan fixes everything step by step, in sessions small enough that each fits comfortably into one context window.

Decisions already made:
- **Breaking changes are allowed.** The package is unpublished, so the version stays `3.0.0-SNAPSHOT`; there is no major version bump.
- **TLS (`wss://`) is implemented** in the library, on both server and client.
- **Target `net10.0` only.** This drops `net8.0` and makes `WebSocketCreationOptions.KeepAliveTimeout` available.

## How to use this plan

- **One session = one section below.** Start each session fresh, with `/clear` or a new chat, and paste its **Start prompt**.
- At the start of the series, copy this file to `docs/production-readiness-plan.md` in the repo. Tick the checkbox of each finished session there, so the next session can read where things stand.
- Work on branch `feature/improve-message-handling`, or one branch per session. Each session ends with build and tests green, then a commit.
- Every session adds unit tests for what it fixes. Keep the CLAUDE.md conventions: MIT header, `///` docs on every member, `ConfigureAwait(false)`, `int` flags with `Interlocked`.
- If a session runs long, stop after a completed numbered step, commit, and note the leftover steps in the plan file.

### When to use plan mode

Most sessions are already planned closely enough to execute directly with their start prompt. Use plan mode only for the sessions that still contain open design decisions:

| Session | Plan mode? | Why |
|---|---|---|
| 1 Foundation | No | Mechanical changes |
| 2 Handshake reader | **Yes** | Where `PrefixedStream` goes, and how it fits with the `INetworkStream` wrapper and the later TLS work |
| 3 Validation fixes | No | A list of small, independent fixes |
| 4 Event queue and send lock | **Yes** | Changes the dispatcher signature (sync → async) and the shared server dispatcher; the biggest structural change |
| 5 Server lifecycle | No (optional) | Steps are concrete; the only open point is the reply for a duplicate id (409 or reject) |
| 6 Client and temp files | No | Steps are concrete |
| 7 Timeouts and hardening | No | Steps are concrete |
| 8 TLS | **Yes** | Option shape (`Uri` or flags), where the stream gets wrapped, certificate handling in tests |
| 9 API cleanup | Short plan mode | Review the list of breaking changes once before you make them |
| 10 Verification | No | Runs tests and fixes what fails |

With plan mode, the start prompt becomes: "Plan Session N of docs/production-readiness-plan.md". Then approve the plan and let that session carry it out.

Order rationale: Session 1 stabilises the build and tests, so every later session tests on the final target. Sessions 2–6 fix correctness bugs, most severe first. Session 7 is hardening, which needs those fixes in place. Session 8 adds TLS on top of the reworked handshake. Sessions 9–10 cover API cleanup, docs and final verification.

---

## [x] Session 1: Foundation (retarget, packaging, stable tests). Size: small

**Start prompt:** "Execute Session 1 of docs/production-readiness-plan.md."

1. Retarget every project (library, unit tests, integration tests, examples) to `net10.0`. CI: set `dotnet-version: 10.0.x`.
2. [Jung.SimpleWebSocket.csproj](src/Jung.SimpleWebSocket/Jung.SimpleWebSocket.csproj): replace `Microsoft.Extensions.Logging` with `Microsoft.Extensions.Logging.Abstractions` plus `Microsoft.Extensions.Options`. Add SourceLink (`Microsoft.SourceLink.GitHub`), `Deterministic` and `ContinuousIntegrationBuild` (when in CI). Keep `3.0.0-SNAPSHOT`.
3. Remove the reflection in [TcpClientWrapper.cs](src/Jung.SimpleWebSocket/Wrappers/TcpClientWrapper.cs). Use the public `TcpClient.Client` setter instead of the internal constructor.
4. Replace fixed test ports (such as 8010) in [SimpleWebSocketTest.cs](tests/Jung.SimpleWebSocket.UnitTests/SimpleWebSocketTest.cs) with free ports. Use port 0, then read the bound port back. This may need the listener to expose its bound port; add an internal or public `Port` read-back.
5. Fix any new analyzer warnings from .NET 10.

**Done when:** `dotnet build` shows 0 warnings, and the tests are green twice in a row.

---

## [x] Session 2: Handshake reader rewrite. Size: large (most important fix)

**Start prompt:** "Execute Session 2 of docs/production-readiness-plan.md."

Problem: [WebSocketUpgradeHandler.AwaitContextAsync](src/Jung.SimpleWebSocket/Wrappers/WebSocketUpgradeHandler.cs) reads once, then reads only while `DataAvailable` is true. Headers split across packets fail to parse. Bytes after the headers (a first frame sent in the same packet) are lost. There is no size limit and no timeout.

1. Read until `\r\n\r\n`, capped by a new option `MaxHandshakeHeaderBytes` (default 16 KB) in `SimpleWebSocketBaseOptions`. Past the limit, the server replies 431 (or 400) and closes; the client throws `WebSocketUpgradeException`. Decode as ASCII/Latin-1 only up to the terminator.
2. Keep the leftover bytes. Add an internal `PrefixedStream` that serves the leftover bytes first and then reads from the network stream. Pass it to `WebSocketHelper.CreateFromStream` in `CreateWebSocket`.
3. Handshake timeout: a new option `HandshakeTimeout` (default 10 s). Apply it with a linked CTS in `ClientHandlingFlow.LoadRequestContext` (server) and in `SimpleWebSocketClient.HandleWebSocketInitiation` (client).
4. A peer that closes during the handshake (`bytesRead == 0`) produces a clear exception, not an empty context.
5. Tests in [WebSocketUpgradeHandlerTests.cs](tests/Jung.SimpleWebSocket.UnitTests/WebSocketUpgradeHandlerTests.cs), with a mock `INetworkStream` that returns data in pieces:
   - headers split byte by byte;
   - headers plus a frame in one read, with the frame still delivered;
   - header limit exceeded;
   - timeout;
   - early EOF.

**Done when:** an end-to-end test passes in which the server sends a message from inside `ClientConnected` and the client receives it.

---

## [x] Session 3: Handshake validation and parsing fixes. Size: medium

**Start prompt:** "Execute Session 3 of docs/production-readiness-plan.md."

Files: [WebContext.cs](src/Jung.SimpleWebSocket/Models/WebContext.cs), [WebSocketUpgradeHandler.cs](src/Jung.SimpleWebSocket/Wrappers/WebSocketUpgradeHandler.cs)

1. `IsWebSocketRequest` must require **both** `Connection: Upgrade` and `Upgrade: websocket`. Today either one is enough.
2. Reject requests with a missing or invalid `Sec-WebSocket-Key`. Also check method `GET` and version `HTTP/1.1`.
3. Client: check the status **code** (101), not the reason phrase text.
4. Client key: generate 16 random bytes with `RandomNumberGenerator`, not `Guid` bytes.
5. Request path: allow query strings, so requests like `?token=…` work. Fix `ValidateRequestPath`, which today assigns the added leading `/` to a local copy only. On the server, expose the path and the query separately.
6. Host header: parse IPv6 addresses (`[::1]:8080`), and use `int.TryParse` for the port. On the client, put brackets around an IPv6 address in the Host header it sends.
7. Reject response headers containing CR or LF (header injection).
8. `Content-Length` must be the UTF-8 **byte** count.
9. Subprotocols: add a server option or an upgrade-event property to choose a subprotocol. Never send an empty `Sec-WebSocket-Protocol` header.
10. Tests for each item in [WebContextTest.cs](tests/Jung.SimpleWebSocket.UnitTests/WebContextTest.cs) and the handler tests.

---

## [x] Session 4: Ordered event delivery and send serialisation. Size: large

**Start prompt:** "Execute Session 4 of docs/production-readiness-plan.md."

Problems:
- [AsyncEventRaiser.RaiseAsyncInNewTask](src/Jung.SimpleWebSocket/Utility/AsyncEventRaiser.cs) starts one `Task.Run` per message, so messages can be handled out of order, and nothing limits the backlog.
- A multi-frame `SendFileAsync` can be interleaved with other sends.

1. One event queue per connection: a bounded `Channel<Func<Task>>` (or `Channel<Action>`) owned by `SimpleWebSocketBase`, with a single consumer task. The client's and server's dispatcher handlers enqueue onto **the sender's** queue. Remember that the server shares one dispatcher.
2. Backpressure: the receive loop awaits the enqueue, so a full queue slows reading. New option `EventQueueCapacity` (default 100 is a sensible starting point). `IMessageDispatcher.Dispatch` may need to become `ValueTask DispatchAsync`; update the processors to match.
3. On disconnect, drain the queue so that `Disconnected`/`ClientDisconnected` is always the last event, then stop the consumer. This also removes the race described in the comment in `RaiseAsyncInNewTask`.
4. Send lock: a `SemaphoreSlim(1,1)` in `SimpleWebSocketBase` that covers `SendDataAsync` and the whole `SendFileAsync`.
5. Dispose the linked `CancellationTokenSource`s in the send methods (`using`).
6. Stop logging message contents at Debug level ([SimpleWebSocketBase.cs:260](src/Jung.SimpleWebSocket/SimpleWebSocketBase.cs#L260)); log the length only.
7. Tests:
   - 1000 messages arrive in order;
   - a slow handler does not reorder messages;
   - concurrent `SendFileAsync` and text sends from several threads, with the peer receiving valid messages;
   - Disconnected is raised last.

---

## [x] Session 5: Server lifecycle and client ids. Size: medium

**Start prompt:** "Execute Session 5 of docs/production-readiness-plan.md."

Files: [SimpleWebSocketServer.cs](src/Jung.SimpleWebSocket/SimpleWebSocketServer.cs), [WebSocketServerClient.cs](src/Jung.SimpleWebSocket/WebSocketServerClient.cs), [ClientHandlingFlow.cs](src/Jung.SimpleWebSocket/Flows/ClientHandlingFlow.cs)

1. Always dispose a connection when `HandleClientAsync` ends. Only the *event* depends on `DisconnectOrigin`; cleanup does not. Server shutdown disposes all clients and closes them **in parallel** (`Task.WhenAll`) with a timeout.
2. `ChangeClientId`:
   - accept any non-empty string (drop the GUID requirement);
   - validate before removing the client, so a failure cannot lose a client;
   - make remove plus add safe, and restore the old id on failure.
3. Allow setting the id during the upgrade event: add a settable `ClientId` on `ClientUpgradeRequestReceivedArgs`, applied before `TryAddClientToActiveUserList`. Reply 409 or reject cleanly when the id is a duplicate, instead of upgrading and then dropping the connection.
4. `Properties` becomes a `ConcurrentDictionary<string, object>`.
5. Accept loop: add a delay after repeated errors so the loop cannot spin. Add a `MaxConnections` option; connections over the limit get a 503 rejection.
6. Simplify the [BasicUserHandlingServerExample](examples/BasicUserHandlingServerExample/Program.cs) to set the user name as the id directly.
7. Tests:
   - a client closed by the server is disposed (the mock `ITcpClient.Dispose` is called);
   - a failed `ChangeClientId` keeps the client;
   - an id set in the upgrade event is used;
   - `MaxConnections` is enforced.

---

## [x] Session 6: Client lifecycle and temp files. Size: medium

**Start prompt:** "Execute Session 6 of docs/production-readiness-plan.md."

Client, in [SimpleWebSocketClient.cs](src/Jung.SimpleWebSocket/SimpleWebSocketClient.cs):
1. Each connection gets its own state (CTS, TcpClient, stream, WebSocket), captured by its own receive task. A finished old loop must never cancel or dispose a newer connection (the reconnect race).
2. `DisconnectAsync` resets `_clientIsDisconnecting` in `finally`.
3. `IsConnected` uses `WebSocket.State == Open`.
4. `ConnectAsync` passes the cancellation token to `TcpClient.ConnectAsync` and adds a `ConnectTimeout` option.

Temp files, in [StreamBinaryToFileProcessor.cs](src/Jung.SimpleWebSocket/MessageProcessors/StreamBinaryToFileProcessor.cs):

5. Use `TempFilesPath` (today it is ignored).
6. Make `IBinaryMessageProcessor` `IAsyncDisposable`, or give it an `AbortAsync`. The receive loop's `finally` aborts an unfinished message, closing the stream and deleting the file.
7. When `BinaryMessageSaved` has no subscriber, clean up right away (close and delete).
8. Default `AutoDeleteTempFiles = true`. Document that the consumer must call `CompleteProcessingAsync`.

9. Tests:
   - disconnect and reconnect quickly, ten times in a loop;
   - an exception in `DisconnectAsync` still allows a later disconnect;
   - an aborted binary message leaves no temp file;
   - `TempFilesPath` is used;
   - no subscriber means no file is left behind.

---

## [x] Session 7: Timeouts, dead-peer detection and hardening. Size: medium

**Start prompt:** "Execute Session 7 of docs/production-readiness-plan.md."

1. Create the WebSocket with `WebSocketCreationOptions` instead of the old overload in [WebSocketHelper.cs](src/Jung.SimpleWebSocket/Helpers/WebSocketHelper.cs). Make `KeepAliveInterval` and `KeepAliveTimeout` options; `KeepAliveTimeout` provides ping/pong dead-peer detection on .NET 10.
2. Add a `CloseTimeout` option (default 5 s). Apply it to every `CloseAsync`: on limit violations in the receive loop, in `DisconnectAsync`, `CloseConnectionAsync` and shutdown. On timeout, abort and dispose. (Session 5 already added a server-only `ShutdownTimeout`, default 5 s, used by `ShutdownServerAsync`. Fold it into `CloseTimeout` or keep both. `SimpleWebSocketServer.CloseClientConnectionAsync` still has no timeout.)
3. Add an `AllowedOrigins` server option, checked in the handshake; requests from other origins get 403. Leave it empty by default, and document it for browser scenarios.
4. Review `DisconnectOrigin` for keep-alive timeouts. Make the field `volatile`, or set it through `Interlocked`.
5. Tests:
   - a peer that never answers a close gets closed after `CloseTimeout`;
   - a peer that stops answering pings is disconnected;
   - a disallowed origin is rejected.

---

## [x] Session 8a: TLS library and tests. Size: large

**Start prompt:** "Execute Session 8a of docs/production-readiness-plan.md."

Done: `NetworkStreamWrapper` became `StreamWrapper(Stream)`, `TlsStreamWrapper` and `Helpers/TlsHelper` run the TLS handshake inside `HandshakeTimeout` before the HTTP reader. Server option `Tls` (`SslServerAuthenticationOptions?`), `WebSocketServerClient.RemoteCertificate`, no 503 with TLS over `MaxConnections` (the connection is closed). Client option `Tls` (`SslClientAuthenticationOptions?`, copied, `TargetHost` defaults to `Host`) and `SimpleWebSocketClientOptions.FromUri`. Tests in `TlsTests.cs` with `TestCertificates.cs`.

---

## [x] Session 8b: TLS examples and docs. Size: small

**Start prompt:** "Execute Session 8b of docs/production-readiness-plan.md."

Done: `examples/TlsServerExample` and `examples/TlsClientExample` (added to the .sln), a "TLS (wss://)" section in both READMEs, and a TLS paragraph in CLAUDE.md.

1. New example projects `TlsServerExample` (PFX from `--pfx`/`--password`, or a self-signed `localhost` certificate whose public part is written to `%TEMP%/simplewebsocket-tls-example.cer`; echo server on 8443) and `TlsClientExample` (`FromUri("wss://localhost:8443/")`, pins the certificate from the `.cer` file or `--cer`; never accepts everything). Add both to the .sln.
2. A short "TLS (wss://)" section in **both** READMEs (server option, client option and `FromUri`, pinning, `MaxConnections` with TLS).
3. CLAUDE.md: where the TLS wrap happens (inside `HandshakeTimeout`, before the HTTP reader), `StreamWrapper`, `TlsHelper`.

---

## [x] Session 9: Public API cleanup and docs. Size: medium

**Start prompt:** "Execute Session 9 of docs/production-readiness-plan.md."

Done: the three endpoint classes and all event args are sealed, the `protected` fields are gone, `CancellationToken? = null` became `CancellationToken = default`, `SendMessageAsync` became `SendTextMessageAsync`, client and server are `IAsyncDisposable`. Beyond the list below: the exception hierarchy (`ClientNotFoundException`, `ClientIdAlreadyExistsException` under `WebSocketServerException`, `WebSocketConnectionException` under `SimpleWebSocketException`), `ConnectedAt` replaces the never-set `FirstSeen`/`LastConnectionTimestamp`, interface doc fixes. Both READMEs have a quick start, options tables and a temp file section; `CHANGELOG.md` is new; the examples use `await using`. Tests in `ApiSurfaceTests.cs`.

1. Make the `protected` fields on public unsealed classes private: `_cancellationTokenSource`, `_options`, `_logger`, `_baseDisposed`, `_disposed`, `_disposing`. Seal the classes that are not meant to be subclassed (`SimpleWebSocketServer`, `WebSocketServerClient`, `SimpleWebSocketClient`). Do this only if no example derives from them.
2. Change `CancellationToken? cancellationToken = null` to `CancellationToken cancellationToken = default` everywhere, for example in `WebSocketServerClient.Send*` and `SendDataAsync`.
3. Make naming consistent: `SendMessageAsync` on the server-side client against `SendTextMessageAsync` on the client should use one name. Add `IAsyncDisposable` where a graceful close is wanted.
4. Update **both** READMEs (root `README.md` and `src/Jung.SimpleWebSocket/docs/README.md`), all examples, and CLAUDE.md. Cover the new options, ordered events, TLS, the temp file contract and the id handling. Add a CHANGELOG entry listing all breaking changes.

---

## [x] Session 10: Compatibility verification and release prep. Size: medium

**Start prompt:** "Execute Session 10 of docs/production-readiness-plan.md."

Done: Autobahn (`tests/Jung.SimpleWebSocket.Autobahn`, results in its README: 0 failures on server and client, 6 deviations from `System.Net.WebSockets` framing documented); `InteropTests` (ClientWebSocket to our server, our client to Kestrel, ws and wss); the `Soak` procedure (20 clients, 6 min ws and 4 min wss: flat); `DisconnectRaceTests`; CI pack, artifact and tag-only publish; `examples/BrowserCheck/index.html` (written, not run in a browser). Library bugs found and fixed: the receive loop ended at `CloseSent` and released the connection under a pending close (the `Aborted` on `DisconnectAsync`); empty messages were dropped. The slow scratch loop was not a close timeout: the client connected to `localhost`, which tried `::1` first (about 2 s per connect) while the server listened on IPv4 only. Version stays `3.0.0-SNAPSHOT` (step 5 happens at release time, by tag `v3.0.0`).

1. Run the Autobahn TestSuite (Docker `crossbario/autobahn-testsuite`) in fuzzingclient mode against the server and in fuzzingserver mode against the client. Fix or document any failures.
2. Cross-check against other implementations: `System.Net.WebSockets.ClientWebSocket` → our server and our client → Kestrel/ASP.NET Core WebSocket server. Add these as unit or integration tests. Do a manual browser check (a small HTML page) over ws and wss.
3. Soak test: an integration procedure with N clients × M minutes. Check that the handle, memory and temp folder counts stay flat.
   Also cover the disconnect race seen in Session 8b, and fix it if it is a library bug:
   - Over `wss://` and `ws://`, a client connects, sends a text message to an echo server and calls `DisconnectAsync` straight away (delays of 0, 5 and 50 ms; at least 60 rounds each). Every round must finish well within `CloseTimeout`, and `DisconnectAsync` must not throw.
   - Once, a client threw `WebSocketClientException("Error closing WebSocket")` with inner `Aborted` from `DisconnectAsync` over TLS, although the server logged a clean close. It was not reproduced with 3 s of idle time. Suspects: the receive loop's `finally` (`connection.CancelAndDispose`) cancels the linked token while `CloseAsync` is still awaiting the close reply.
   - A scratch loop of this kind (180 rounds, echo handler with try/catch) did not finish within 2 minutes, which hints at a close that waits for `CloseTimeout` (5 s) per round. Measure the time per round to find out.
   - The server's echo handler must catch exceptions, because the client may already be closed when the answer is sent.
4. CI: add a `dotnet pack` step and upload the package as an artifact. Publish to NuGet only on tags.
5. Change `3.0.0-SNAPSHOT` to `3.0.0` only when actually releasing.

---

## Verification (each session)

```bash
dotnet build            # 0 warnings
dotnet test --verbosity normal
```

Also run the session's relevant integration procedure or example: `dotnet run --project tests/Jung.SimpleWebSocket.IntegrationTests`, or the example client and server pair. Sessions 2, 4, 5, 6 and 8 must include at least one real end-to-end test over a socket, not only mocks.
