// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket;
using Jung.SimpleWebSocket.Models;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TlsServerExample
{
    internal class Program
    {
        /// <summary>
        /// An example of a secure (wss://) echo server for text and binary messages using the Jung.SimpleWebSocket library.
        /// </summary>
        /// <remarks>
        /// Usage: <c>TlsServerExample [--pfx file.pfx --password secret]</c>.
        /// Without <c>--pfx</c> the server creates a self-signed certificate for <c>localhost</c> and writes its public part to
        /// <see cref="CertificateFilePath"/>, so that the TlsClientExample can pin it.
        /// </remarks>
        static async Task Main(string[] args)
        {
            var pfxPath = GetArgument(args, "--pfx");
            var password = GetArgument(args, "--password");

            X509Certificate2 certificate;
            if (pfxPath != null)
            {
                certificate = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password);
                Console.WriteLine($"Using the certificate from {pfxPath}.");
            }
            else
            {
                certificate = CreateSelfSignedCertificate();
                File.WriteAllBytes(CertificateFilePath, certificate.Export(X509ContentType.Cert));
                Console.WriteLine($"Created a self-signed certificate for localhost. Its public part is in {CertificateFilePath}.");
            }

            using (certificate)
            {
                var serverOptions = new SimpleWebSocketServerOptions
                {
                    Port = 8443,
                    LocalIpAddress = IPAddress.Any,
                    // Setting Tls turns the server into a wss:// server. Every connection is secured before the HTTP request is read.
                    Tls = new SslServerAuthenticationOptions { ServerCertificate = certificate }
                };

                await using var server = new SimpleWebSocketServer(serverOptions);

                server.ClientConnected += (s, e) => Console.WriteLine($"Client connected: {e.ClientId}");
                server.ClientDisconnected += (s, e) => Console.WriteLine($"Client disconnected: {e.Client.Id}, Reason: {e.ClosingStatusDescription}");

                // Echo every text message back to the sender.
                // The event handler is not async, so exceptions must be caught here.
                server.MessageReceived += async (s, e) =>
                {
                    Console.WriteLine($"Message received from {e.ClientId}: {e.Message}");
                    try
                    {
                        if (server.TryGetClientById(e.ClientId, out var client))
                        {
                            await client.SendTextMessageAsync($"Echo: {e.Message}");
                        }
                    }
                    catch (Exception exception)
                    {
                        Console.WriteLine($"Could not answer {e.ClientId}: {exception.Message}");
                    }
                };

                // Echo every binary message back to the sender (the default processing mode keeps it in memory as a byte array).
                server.BinaryMessageReceived += async (s, e) =>
                {
                    Console.WriteLine($"Binary message received from {e.ClientId}: {e.Message.Length} bytes");
                    try
                    {
                        if (server.TryGetClientById(e.ClientId, out var client))
                        {
                            await client.SendBinaryDataAsync(e.Message);
                        }
                    }
                    catch (Exception exception)
                    {
                        Console.WriteLine($"Could not answer {e.ClientId}: {exception.Message}");
                    }
                };

                server.Start();
                Console.WriteLine($"Secure server started, listening on wss://localhost:{serverOptions.Port}/");
                Console.WriteLine("Press Enter to stop the server...");
                Console.ReadLine();

                await server.ShutdownServerAsync();
            }
        }

        /// <summary>
        /// The file the public part of the self-signed certificate is written to.
        /// </summary>
        private static string CertificateFilePath => Path.Combine(Path.GetTempPath(), "simplewebsocket-tls-example.cer");

        /// <summary>
        /// Creates a short-lived self-signed certificate that is valid for <c>localhost</c> and the loopback addresses.
        /// </summary>
        /// <returns>The certificate with its private key.</returns>
        private static X509Certificate2 CreateSelfSignedCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            names.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
            // 1.3.6.1.5.5.7.3.1 = server authentication
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            // Windows (SChannel) can not use an ephemeral key for a server, so the certificate is exported and loaded again.
            return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        }

        /// <summary>
        /// Returns the value that follows the given option name, or <c>null</c> if the option is missing.
        /// </summary>
        /// <param name="args">The command line arguments.</param>
        /// <param name="name">The name of the option, for example <c>--pfx</c>.</param>
        /// <returns>The value of the option.</returns>
        private static string? GetArgument(string[] args, string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
    }
}
