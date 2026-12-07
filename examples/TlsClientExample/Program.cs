// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket;
using Jung.SimpleWebSocket.Models;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TlsClientExample
{
    internal class Program
    {
        /// <summary>
        /// An example of a secure (wss://) client that pins the certificate of the server.
        /// </summary>
        /// <remarks>
        /// Usage: <c>TlsClientExample [--cer server.cer]</c>.
        /// Without <c>--cer</c> the certificate that the TlsServerExample wrote to the temp folder is used.
        /// </remarks>
        static async Task Main(string[] args)
        {
            var cerPath = GetArgument(args, "--cer")
                ?? Path.Combine(Path.GetTempPath(), "simplewebsocket-tls-example.cer");
            if (!File.Exists(cerPath))
            {
                Console.WriteLine($"Certificate file {cerPath} not found. Start the TlsServerExample first or pass --cer.");
                return;
            }

            using var pinnedCertificate = X509CertificateLoader.LoadCertificateFromFile(cerPath);
            var pinnedHash = pinnedCertificate.GetCertHash(HashAlgorithmName.SHA256);

            // FromUri sets host, port and request path, and for wss:// default TLS options.
            var clientOptions = SimpleWebSocketClientOptions.FromUri("wss://localhost:8443/");

            // The self-signed certificate is not trusted by the operating system, so the default validation would fail.
            // Instead of switching the validation off, accept exactly the certificate we know (pinning).
            clientOptions.Tls!.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
            {
                if (certificate == null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                {
                    return false;
                }
                // The chain error of a self-signed certificate is expected, the hash comparison replaces it.
                using var presented = new X509Certificate2(certificate);
                return CryptographicOperations.FixedTimeEquals(presented.GetCertHash(HashAlgorithmName.SHA256), pinnedHash);
            };

            await using var client = new SimpleWebSocketClient(clientOptions);
            client.Disconnected += (s, e) => Console.WriteLine($"Disconnected from the server. Reason: {e.ClosingStatusDescription}");
            client.MessageReceived += (s, e) => Console.WriteLine($"Message received from server: {e.Message}");

            try
            {
                await client.ConnectAsync();
                Console.WriteLine("Client connected to the server over TLS.");

                Console.WriteLine("Sending message to the server: Hello, secure server!");
                await client.SendTextMessageAsync("Hello, secure server!");

                Console.WriteLine("Press Enter to stop the client...");
                Console.ReadLine();

                await client.DisconnectAsync("Client is shutting down");
            }
            catch (Exception exception)
            {
                var message = exception.Message;
                if (exception.InnerException != null)
                {
                    message += $" Inner exception: {exception.InnerException.Message}";
                }
                Console.WriteLine($"An error occurred: {message}");
            }
        }

        /// <summary>
        /// Returns the value that follows the given option name, or <c>null</c> if the option is missing.
        /// </summary>
        /// <param name="args">The command line arguments.</param>
        /// <param name="name">The name of the option, for example <c>--cer</c>.</param>
        /// <returns>The value of the option.</returns>
        private static string? GetArgument(string[] args, string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }
    }
}
