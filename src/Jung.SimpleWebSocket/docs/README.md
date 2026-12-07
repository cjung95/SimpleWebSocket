# Jung.SimpleWebSocket

Jung.SimpleWebSocket is library for working with WebSocket connections in .NET. 
It is built on top of the `System.Net.WebSockets` namespace and provides a simple API for creating WebSocket clients and servers.
The library is designed to give you full access to the WebSocket connection process. 
You also don't need admin rights to bind the server to a port, as the library uses the `HttpListener` class to listen for incoming WebSocket connections.

## Installation

You can install Jung.SimpleWebSocket via NuGet package manager or by manually downloading and building the library.

### NuGet Package Manager

1. Open the NuGet Package Manager Console in Visual Studio.
2. Run the following command to install the package: `Install-Package Jung.SimpleWebSocket`.

### Manual Download

1. Go to the [Jung.SimpleWebSocket GitHub repository](https://github.com/cjung95/SimpleWebSocket).
2. Click on the "Code" button and select "Download ZIP" to download the library.
3. Extract the ZIP file to a location of your choice.
4. Build the solution in Visual Studio.
5. Add a reference to the `Jung.SimpleWebSocket.dll` file in your project.

## Usage

Events of one connection are raised one after another, in the order the messages arrived. The disconnect event is always the last one. Each connection queues at most `EventQueueCapacity` events (default 100). When the queue is full, reading pauses until a handler finishes, so a slow handler slows the connection down. Do not block a handler synchronously on a disconnect or close of the same connection.

Every client has an id, a generated GUID by default. Any non-empty string is a valid id, for example a user name. Set `ClientId` on the arguments of the `ClientUpgradeRequestReceivedAsync` event to choose it before the connection is established. If another client already uses that id, the server answers the request with `409 Conflict` and no connection is made. To rename a connected client, call `ChangeClientId`; if that fails, the client keeps its old id. `WebSocketServerClient.Properties` is a thread-safe dictionary for your own data.

The server releases the connection of every client when it ends, whoever ended it. `ShutdownServerAsync` closes all clients in parallel. `MaxConnections` limits the number of simultaneous connections, including those still in the handshake (default 0, no limit). A connection over the limit gets `503 Service Unavailable`.

Dead peers and stuck closes are handled by three options that both client and server have. `KeepAliveInterval` (default 30 seconds) sets how often a ping is sent, and `KeepAliveTimeout` (default 20 seconds) how long the peer has to answer it. A peer that does not answer is aborted, and the disconnected event is raised with `DisconnectOrigin.Remote`. The peer can only answer while the connection is reading, so a handler that keeps the event queue full for longer than interval plus timeout makes the peer drop the connection; keep handlers short or raise the timeout. `CloseTimeout` (default 5 seconds) limits every close handshake: `DisconnectAsync`, `CloseClientConnectionAsync`, the server shutdown and the close after a violated size limit. A peer that does not answer the close frame in time is aborted and the call returns normally. Use `Timeout.InfiniteTimeSpan` to switch a timeout off.

The server option `AllowedOrigins` is empty by default, which allows every origin. Set it when browsers connect, for example `AllowedOrigins = ["https://app.example.com"]`: browsers send the `Origin` header with every WebSocket handshake, and a web page on any other site could otherwise open a connection with the user's cookies. A request from another origin gets `403 Forbidden` before `ClientUpgradeRequestReceivedAsync` is raised. A request without an `Origin` header is allowed, because only browsers send it, so this is not a way to authenticate other clients.

Using Jung.SimpleWebSocket is straightforward. For ready-to-run server and client examples, see the `examples/` folder on the [Jung.SimpleWebSocket GitHub repository](https://github.com/cjung95/SimpleWebSocket).

### TLS (wss://)

Set the server option `Tls` to serve `wss://`. Every connection is then secured with TLS before the HTTP request is read; a client that fails the TLS handshake is disconnected. The TLS handshake and the WebSocket upgrade together must finish within `HandshakeTimeout`.

```csharp
var serverOptions = new SimpleWebSocketServerOptions
{
    Port = 8443,
    Tls = new SslServerAuthenticationOptions { ServerCertificate = certificate }
};
```

On the client, set `Tls` to `new SslClientAuthenticationOptions()` to validate the server certificate with the operating system, or use `SimpleWebSocketClientOptions.FromUri("wss://example.com:8443/chat")`, which sets host, port, request path and default TLS options (`ws://` addresses leave `Tls` empty). `TargetHost` defaults to the host you connect to, and your options object is not changed.

To trust a self-signed certificate, pin it with a `RemoteCertificateValidationCallback` that compares the certificate (for example its SHA-256 hash) with the one you know. Do not return `true` for every certificate; that switches the protection off.

```csharp
var clientOptions = SimpleWebSocketClientOptions.FromUri("wss://localhost:8443/");
clientOptions.Tls!.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
    certificate != null
    && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0
    && new X509Certificate2(certificate).GetCertHash(HashAlgorithmName.SHA256).SequenceEqual(pinnedHash);
```

For mutual TLS, set `ClientCertificateRequired` and a validation callback on the server and `ClientCertificates` on the client. The client certificate is available as `WebSocketServerClient.RemoteCertificate` in `ClientUpgradeRequestReceivedAsync`.

With `Tls` set, a connection over `MaxConnections` is closed without an answer instead of receiving `503`, because a TLS client cannot read a plain HTTP response and a TLS handshake would cost CPU while the server is overloaded. The `TlsServerExample` and `TlsClientExample` projects in the GitHub repository show a complete setup.

## Contributing

Contributions are welcome! If you find a bug or have a feature request, please open an issue on the [Jung.SimpleWebSocket GitHub repository](https://github.com/cjung95/SimpleWebSocket/issues).

## License

Jung.SimpleWebSocket is licensed under the [MIT License](https://github.com/cjung95/SimpleWebSocket/blob/main/LICENSE.txt).
