// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Models;
using NUnit.Framework;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// A client that sends a message and disconnects straight away must close cleanly and quickly, over ws:// and wss://.
    /// The close handshake races with the receive loop of the client and with the echo of the server.
    /// </summary>
    [TestFixture]
    public class DisconnectRaceTests
    {
        private const int Rounds = 60;
        private static readonly TimeSpan _closeTimeout = TimeSpan.FromSeconds(5);

        private X509Certificate2 _certificate = null!;

        [OneTimeSetUp]
        public void CreateCertificate() => _certificate = TestCertificates.Create();

        [OneTimeTearDown]
        public void DisposeCertificate() => _certificate.Dispose();

        [Test]
        public Task Ws_SendAndDisconnectImmediately([Values(0, 5, 50)] int delayMilliseconds)
            => RunRoundsAsync(useTls: false, delayMilliseconds);

        [Test]
        public Task Wss_SendAndDisconnectImmediately([Values(0, 5, 50)] int delayMilliseconds)
            => RunRoundsAsync(useTls: true, delayMilliseconds);

        private async Task RunRoundsAsync(bool useTls, int delayMilliseconds)
        {
            var serverOptions = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0, CloseTimeout = _closeTimeout };
            if (useTls)
            {
                serverOptions.Tls = new SslServerAuthenticationOptions { ServerCertificate = _certificate };
            }

            await using var server = new SimpleWebSocketServer(serverOptions);
            server.MessageReceived += async (_, args) =>
            {
                // The client may already be closed when the answer is sent.
                try
                {
                    await server.GetClientById(args.ClientId).SendTextMessageAsync(args.Message);
                }
                catch (Exception)
                {
                }
            };
            server.Start();

            var thumbprint = _certificate.Thumbprint;
            var slowest = TimeSpan.Zero;
            var slowestConnect = TimeSpan.Zero;
            var total = Stopwatch.StartNew();

            for (var round = 0; round < Rounds; round++)
            {
                var clientOptions = new SimpleWebSocketClientOptions
                {
                    IPAddress = IPAddress.Loopback,
                    Port = server.Port,
                    CloseTimeout = _closeTimeout,
                    Tls = useTls
                        ? new SslClientAuthenticationOptions
                        {
                            RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate != null && new X509Certificate2(certificate).Thumbprint == thumbprint
                        }
                        : null
                };

                await using var client = new SimpleWebSocketClient(clientOptions);
                var connectTimer = Stopwatch.StartNew();
                await client.ConnectAsync();
                connectTimer.Stop();
                slowestConnect = connectTimer.Elapsed > slowestConnect ? connectTimer.Elapsed : slowestConnect;
                await client.SendTextMessageAsync($"round {round}");
                if (delayMilliseconds > 0)
                {
                    await Task.Delay(delayMilliseconds);
                }

                var roundTimer = Stopwatch.StartNew();
                Assert.DoesNotThrowAsync(() => client.DisconnectAsync(), $"Round {round} threw.");
                roundTimer.Stop();

                if (roundTimer.Elapsed > slowest)
                {
                    slowest = roundTimer.Elapsed;
                }

                Assert.That(roundTimer.Elapsed, Is.LessThan(_closeTimeout / 2), $"Round {round} waited for the close timeout.");
            }

            TestContext.Out.WriteLine($"{Rounds} rounds in {total.Elapsed.TotalSeconds:F1} s, slowest connect {slowestConnect.TotalMilliseconds:F0} ms, slowest disconnect {slowest.TotalMilliseconds:F0} ms.");
        }
    }
}
