// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Helpers;
using Jung.SimpleWebSocket.Models;
using NUnit.Framework;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Tests of TLS (wss://) over real sockets.
    /// </summary>
    [TestFixture]
    public class TlsTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);
        private X509Certificate2 _certificate = null!;

        [OneTimeSetUp]
        public void CreateCertificate() => _certificate = TestCertificates.Create();

        [OneTimeTearDown]
        public void DisposeCertificate() => _certificate.Dispose();

        private SimpleWebSocketServer StartServer(Action<SimpleWebSocketServerOptions>? configure = null, X509Certificate2? certificate = null)
        {
            var options = new SimpleWebSocketServerOptions
            {
                LocalIpAddress = IPAddress.Loopback,
                Port = 0,
                Tls = new SslServerAuthenticationOptions { ServerCertificate = certificate ?? _certificate }
            };
            configure?.Invoke(options);
            var server = new SimpleWebSocketServer(options);
            server.Start();
            return server;
        }

        private SslClientAuthenticationOptions Pinned(X509Certificate2? pinned = null)
        {
            var thumbprint = (pinned ?? _certificate).Thumbprint;
            return new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is X509Certificate2 c ? c.Thumbprint == thumbprint : certificate != null && new X509Certificate2(certificate).Thumbprint == thumbprint
            };
        }

        private SimpleWebSocketClient CreateClient(int port, SslClientAuthenticationOptions? tls, string host = "localhost")
            => new(new SimpleWebSocketClientOptions { HostName = host, Port = port, Tls = tls });

        [Test]
        public async Task Wss_RoundTrip_TextAndBinaryInBothDirections()
        {
            using var server = StartServer();
            server.ClientConnected += async (_, args) => await server.GetClientById(args.ClientId).SendTextMessageAsync("hello from server");
            var serverText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverBinary = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, args) => serverText.TrySetResult(args.Message);
            server.BinaryMessageReceived += (_, args) => serverBinary.TrySetResult(args.Message);

            using var client = CreateClient(server.Port, Pinned());
            var clientText = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.MessageReceived += (_, args) => clientText.TrySetResult(args.Message);

            await client.ConnectAsync();

            Assert.That(await clientText.Task.WaitAsync(_wait), Is.EqualTo("hello from server"));
            await client.SendTextMessageAsync("hello from client");
            await client.SendBinaryDataAsync([1, 2, 3]);
            Assert.That(await serverText.Task.WaitAsync(_wait), Is.EqualTo("hello from client"));
            Assert.That(await serverBinary.Task.WaitAsync(_wait), Is.EqualTo(new byte[] { 1, 2, 3 }));
            await client.DisconnectAsync();
        }

        [Test]
        public async Task FromUri_Wss_ConnectsAndServerSeesPathAndQuery()
        {
            using var server = StartServer();
            var seen = new TaskCompletionSource<(string Path, string Query)>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                seen.TrySetResult((args.WebContext.RequestPath, args.WebContext.Query));
                return Task.CompletedTask;
            };

            var options = SimpleWebSocketClientOptions.FromUri($"wss://localhost:{server.Port}/chat?x=1");
            options.Tls = Pinned();
            using var client = new SimpleWebSocketClient(options);
            await client.ConnectAsync();

            var (path, query) = await seen.Task.WaitAsync(_wait);
            Assert.That(path, Is.EqualTo("/chat"));
            Assert.That(query, Does.Contain("x=1"));
            await client.DisconnectAsync();
        }

        [Test]
        public async Task UntrustedSelfSignedCertificate_IsRejectedWithDefaultValidation()
        {
            using var server = StartServer();
            using var client = CreateClient(server.Port, new SslClientAuthenticationOptions());

            Assert.ThrowsAsync<WebSocketUpgradeException>(() => client.ConnectAsync());
            Assert.That(client.IsConnected, Is.False);
            await WaitForAsync(() => server.ActiveClients.IsEmpty);
        }

        [Test]
        public async Task CertificateForOtherName_IsRejectedByNameCheck()
        {
            using var other = TestCertificates.Create("other.example");
            using var server = StartServer(certificate: other);
            // Accepts the certificate only if there are no policy errors, so the name mismatch (and the missing trust) rejects it.
            var tls = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, errors) => errors == SslPolicyErrors.None
            };
            using var client = CreateClient(server.Port, tls);

            Assert.ThrowsAsync<WebSocketUpgradeException>(() => client.ConnectAsync());
            await WaitForAsync(() => server.ActiveClients.IsEmpty);
        }

        [Test]
        public async Task PinnedOtherCertificate_IsRejected()
        {
            using var other = TestCertificates.Create();
            using var server = StartServer();
            using var client = CreateClient(server.Port, Pinned(other));

            Assert.ThrowsAsync<WebSocketUpgradeException>(() => client.ConnectAsync());
            await WaitForAsync(() => server.ActiveClients.IsEmpty);
        }

        [Test]
        public async Task Server_SilentPeer_TlsHandshakeTimesOut()
        {
            using var server = StartServer(o => o.HandshakeTimeout = TimeSpan.FromMilliseconds(300));
            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, server.Port);

            var read = await raw.GetStream().ReadAsync(new byte[16]).AsTask().WaitAsync(_wait);
            Assert.That(read, Is.EqualTo(0));
        }

        [Test]
        public async Task Client_SilentServer_TlsHandshakeTimesOut()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var accepted = listener.AcceptTcpClientAsync();

            using var client = new SimpleWebSocketClient(new SimpleWebSocketClientOptions
            {
                HostName = "localhost",
                Port = port,
                Tls = Pinned(),
                HandshakeTimeout = TimeSpan.FromMilliseconds(300)
            });

            var exception = Assert.ThrowsAsync<WebSocketUpgradeException>(() => client.ConnectAsync());
            Assert.That(exception!.Message, Does.Contain("timed out"));
            await Task.CompletedTask;
        }

        [Test]
        public async Task PlainClient_ToTlsServer_FailsAndServerStaysUsable()
        {
            using var server = StartServer(o => o.HandshakeTimeout = TimeSpan.FromSeconds(2));
            using (var plain = CreateClient(server.Port, tls: null))
            {
                Assert.ThrowsAsync<WebSocketUpgradeException>(() => plain.ConnectAsync());
            }

            using var client = CreateClient(server.Port, Pinned());
            await client.ConnectAsync();
            Assert.That(client.IsConnected, Is.True);
            await client.DisconnectAsync();
        }

        [Test]
        public async Task MutualTls_ClientCertificateIsVisibleInUpgradeEvent()
        {
            using var clientCertificate = TestCertificates.Create("client");
            var seen = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = StartServer(o =>
            {
                o.Tls = new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        certificate != null && new X509Certificate2(certificate).Thumbprint == clientCertificate.Thumbprint
                };
            });
            server.ClientUpgradeRequestReceivedAsync += (_, args, _) =>
            {
                seen.TrySetResult(args.Client.RemoteCertificate == null ? null : new X509Certificate2(args.Client.RemoteCertificate).Thumbprint);
                return Task.CompletedTask;
            };

            var tls = Pinned();
            tls.ClientCertificates = new X509CertificateCollection { clientCertificate };
            using var client = CreateClient(server.Port, tls);
            await client.ConnectAsync();

            Assert.That(await seen.Task.WaitAsync(_wait), Is.EqualTo(clientCertificate.Thumbprint));
            await client.DisconnectAsync();
        }

        [Test]
        public void CreateClientOptions_CopiesAllPropertiesAndFillsTargetHost()
        {
            var source = new SslClientAuthenticationOptions
            {
                AllowRenegotiation = true,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                ClientCertificates = new X509CertificateCollection()
            };

            var copy = TlsHelper.CreateClientOptions(source, "example.com");

            Assert.That(copy, Is.Not.SameAs(source));
            Assert.That(copy.TargetHost, Is.EqualTo("example.com"));
            Assert.That(source.TargetHost, Is.Null.Or.Empty);
            foreach (var property in typeof(SslClientAuthenticationOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(p => p.SetMethod is { IsPublic: true } && p.Name != nameof(SslClientAuthenticationOptions.TargetHost)))
            {
                Assert.That(property.GetValue(copy), Is.EqualTo(property.GetValue(source)), property.Name);
            }
        }

        [Test]
        public void CreateClientOptions_KeepsExplicitTargetHost()
        {
            var copy = TlsHelper.CreateClientOptions(new SslClientAuthenticationOptions { TargetHost = "explicit" }, "example.com");
            Assert.That(copy.TargetHost, Is.EqualTo("explicit"));
        }

        [TestCase("ws://example.com/chat?a=1", 80, false)]
        [TestCase("wss://example.com/chat?a=1", 443, true)]
        [TestCase("wss://example.com:8443", 8443, true)]
        public void FromUri_SetsHostPortPathAndTls(string uri, int port, bool tls)
        {
            var options = SimpleWebSocketClientOptions.FromUri(uri);

            Assert.That(options.HostName, Is.EqualTo("example.com"));
            Assert.That(options.Port, Is.EqualTo(port));
            Assert.That(options.Tls != null, Is.EqualTo(tls));
            Assert.That(options.RequestPath, Does.StartWith("/"));
            if (uri.Contains('?')) Assert.That(options.RequestPath, Is.EqualTo("/chat?a=1"));
        }

        [Test]
        public void FromUri_Ipv6Literal_UsesIpAddress()
        {
            var options = SimpleWebSocketClientOptions.FromUri("wss://[::1]:9000/x");

            Assert.That(options.IPAddress, Is.EqualTo(IPAddress.IPv6Loopback));
            Assert.That(options.HostName, Is.Null);
            Assert.That(options.Host, Is.EqualTo("::1"));
            Assert.That(options.Port, Is.EqualTo(9000));
        }

        [TestCase("http://example.com")]
        [TestCase("tcp://example.com")]
        public void FromUri_OtherScheme_Throws(string uri)
        {
            Assert.Throws<ArgumentException>(() => SimpleWebSocketClientOptions.FromUri(uri));
        }

        private static async Task WaitForAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + _wait;
            while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.That(condition(), Is.True, "The condition was not met in time.");
        }
    }
}
