// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Models;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Jung.SimpleWebSocket.IntegrationTests.Tests
{
    /// <summary>
    /// Runs a server and N clients in this process for M minutes and checks that handles, memory, threads and the temp folder stay flat.
    /// </summary>
    /// <remarks>
    /// Settings come from environment variables (or a prompt when there are none and the input is not redirected):
    /// <c>SOAK_CLIENTS</c> (default 20), <c>SOAK_MINUTES</c> (default 2), <c>SOAK_TLS</c> (<c>true</c> for wss://, default false),
    /// <c>SOAK_SAMPLE_SECONDS</c> (default 10). The exit code is 1 when a metric keeps growing.
    /// </remarks>
    [TestInformation(Role = "Both", Description = "Soak test - N clients for M minutes against a server in this process; checks handle, memory, thread and temp file counts", QuietLogging = true)]
    internal class SoakTest(ILogger<SoakTest> logger) : BaseTest(logger)
    {
        private sealed record Sample(TimeSpan Elapsed, int Handles, int Threads, long ManagedMegabytes, long WorkingSetMegabytes, int TempFiles, int ActiveClients, long Messages, long Connects, long Errors);

        private long _messages;
        private long _connects;
        private long _errors;

        internal override async Task RunAsync()
        {
            var clientCount = ReadSetting("SOAK_CLIENTS", "Number of clients", 20);
            var minutes = ReadSetting("SOAK_MINUTES", "Minutes to run", 2);
            var useTls = ReadSetting("SOAK_TLS", "Use wss:// (1 = yes)", 0, "true") != 0;
            var sampleSeconds = ReadSetting("SOAK_SAMPLE_SECONDS", "Seconds between samples", 10);

            var tempDirectory = Path.Combine(Path.GetTempPath(), "simplewebsocket-soak-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(tempDirectory);
            using var certificate = useTls ? CreateCertificate() : null;

            var serverOptions = new SimpleWebSocketServerOptions
            {
                LocalIpAddress = IPAddress.Loopback,
                Port = 0,
                MessageProcessingMode = BinaryMessageProcessingMode.StreamBinaryToFile,
                TempFilesPath = tempDirectory,
                Tls = certificate == null ? null : new SslServerAuthenticationOptions { ServerCertificate = certificate }
            };

            Console.WriteLine($"Soak test: {clientCount} clients, {minutes} min, {(useTls ? "wss" : "ws")}://, temp folder {tempDirectory}");

            var samples = new List<Sample>();
            await using (var server = new SimpleWebSocketServer(serverOptions))
            {
                server.MessageReceived += async (_, args) =>
                {
                    Interlocked.Increment(ref _messages);
                    try { await server.GetClientById(args.ClientId).SendTextMessageAsync(args.Message.Length.ToString()); } catch (Exception) { }
                };
                server.BinaryMessageSaved += async (_, args) =>
                {
                    Interlocked.Increment(ref _messages);
                    // The consumer owns the file and must complete the processing, also when it fails.
                    await args.CompleteProcessingAsync();
                };
                server.Start();

                using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(minutes));
                var clientTasks = Enumerable.Range(0, clientCount).Select(i => Task.Run(() => RunClientAsync(i, server.Port, certificate?.Thumbprint, stop.Token))).ToArray();

                var timer = Stopwatch.StartNew();
                var interval = TimeSpan.FromSeconds(sampleSeconds);
                Console.WriteLine("elapsed  handles threads managedMB workingSetMB tempFiles active  messages connects errors");
                while (!stop.IsCancellationRequested)
                {
                    try { await Task.Delay(interval, stop.Token); } catch (OperationCanceledException) { }
                    var sample = TakeSample(timer.Elapsed, tempDirectory, server);
                    samples.Add(sample);
                    Console.WriteLine($"{sample.Elapsed:mm\\:ss}   {sample.Handles,7} {sample.Threads,7} {sample.ManagedMegabytes,9} {sample.WorkingSetMegabytes,12} {sample.TempFiles,9} {sample.ActiveClients,6} {sample.Messages,9} {sample.Connects,8} {sample.Errors,6}");
                }

                await Task.WhenAll(clientTasks);
                // Give the server a moment to release the last connections.
                for (var i = 0; i < 100 && server.ClientCount != 0; i++)
                {
                    await Task.Delay(100);
                }
                samples.Add(TakeSample(timer.Elapsed, tempDirectory, server));
            }

            var finalTempFiles = Directory.GetFiles(tempDirectory).Length;
            Directory.Delete(tempDirectory, recursive: true);
            Evaluate(samples, finalTempFiles);
        }

        private async Task RunClientAsync(int index, int port, string? thumbprint, CancellationToken stop)
        {
            var random = new Random(index);
            while (!stop.IsCancellationRequested)
            {
                var options = new SimpleWebSocketClientOptions
                {
                    IPAddress = IPAddress.Loopback,
                    Port = port,
                    Tls = thumbprint == null ? null : new SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate != null && new X509Certificate2(certificate).Thumbprint == thumbprint
                    }
                };

                var client = new SimpleWebSocketClient(options);
                try
                {
                    client.MessageReceived += (_, _) => Interlocked.Increment(ref _messages);
                    await client.ConnectAsync(stop).ConfigureAwait(false);
                    Interlocked.Increment(ref _connects);

                    // One connection lives for 5 - 15 seconds and sends a mix of text and binary messages.
                    var lifetime = DateTime.UtcNow.AddSeconds(random.Next(5, 16));
                    while (DateTime.UtcNow < lifetime && !stop.IsCancellationRequested)
                    {
                        if (random.Next(3) == 0)
                        {
                            var data = new byte[random.Next(1, 1024 * 1024)];
                            random.NextBytes(data);
                            await client.SendBinaryDataAsync(data, stop).ConfigureAwait(false);
                        }
                        else
                        {
                            await client.SendTextMessageAsync(new string('x', random.Next(1, 50_000)), stop).ConfigureAwait(false);
                        }
                        await Task.Delay(random.Next(20, 400), stop).ConfigureAwait(false);
                    }

                    if (random.Next(5) == 0 && !stop.IsCancellationRequested)
                    {
                        // Drop the connection in the middle of a large binary message, without a close handshake.
                        var data = new byte[8 * 1024 * 1024];
                        random.NextBytes(data);
                        var send = client.SendBinaryDataAsync(data);
                        await Task.Delay(random.Next(1, 20)).ConfigureAwait(false);
                        client.Dispose();
                        try { await send.ConfigureAwait(false); } catch (Exception) { }
                    }
                    else
                    {
                        await client.DisconnectAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                    // The run is over and the current send was canceled. That is not an error of the library.
                }
                catch (Exception exception)
                {
                    Interlocked.Increment(ref _errors);
                    _logger.LogWarning(exception, "Client {index} failed.", index);
                    await Task.Delay(500).ConfigureAwait(false);
                }
                finally
                {
                    try { await client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                }
            }
        }

        private Sample TakeSample(TimeSpan elapsed, string tempDirectory, SimpleWebSocketServer server)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var process = Process.GetCurrentProcess();
            return new Sample(
                elapsed,
                process.HandleCount,
                process.Threads.Count,
                GC.GetTotalMemory(false) / (1024 * 1024),
                process.WorkingSet64 / (1024 * 1024),
                Directory.GetFiles(tempDirectory).Length,
                server.ClientCount,
                Interlocked.Read(ref _messages),
                Interlocked.Read(ref _connects),
                Interlocked.Read(ref _errors));
        }

        /// <summary>
        /// Compares the second with the last quarter of the run (the first quarter is warm-up) and prints a verdict.
        /// </summary>
        private void Evaluate(List<Sample> samples, int finalTempFiles)
        {
            var failures = new List<string>();
            var final = samples[^1];
            var body = samples.Take(samples.Count - 1).ToList();

            if (body.Count >= 4)
            {
                var quarter = Math.Max(1, body.Count / 4);
                var early = body.Skip(quarter).Take(quarter).ToList();
                var late = body.Skip(body.Count - quarter).ToList();

                Check("handles", early.Average(s => s.Handles), late.Average(s => s.Handles), 1.10, 50);
                Check("threads", early.Average(s => s.Threads), late.Average(s => s.Threads), 1.25, 20);
                Check("managed memory (MB)", early.Average(s => s.ManagedMegabytes), late.Average(s => s.ManagedMegabytes), 1.25, 30);
                Check("working set (MB)", early.Average(s => s.WorkingSetMegabytes), late.Average(s => s.WorkingSetMegabytes), 1.5, 150);

                void Check(string name, double earlyAverage, double lateAverage, double factor, double slack)
                {
                    var growing = lateAverage > earlyAverage * factor + slack;
                    Console.WriteLine($"  {name}: {earlyAverage:F0} -> {lateAverage:F0} {(growing ? "GROWING" : "flat")}");
                    if (growing)
                    {
                        failures.Add($"{name} grows: {earlyAverage:F0} -> {lateAverage:F0}");
                    }
                }
            }
            else
            {
                Console.WriteLine("  Too few samples to compare. Run longer or sample more often.");
            }

            if (final.ActiveClients != 0)
            {
                failures.Add($"{final.ActiveClients} clients are still registered on the server at the end");
            }
            if (finalTempFiles != 0)
            {
                failures.Add($"{finalTempFiles} temp files are left over at the end");
            }
            if (final.Errors != 0)
            {
                failures.Add($"{final.Errors} client errors (see the log)");
            }

            Console.WriteLine($"  messages: {final.Messages}, connects: {final.Connects}, errors: {final.Errors}, temp files left: {finalTempFiles}");
            if (failures.Count == 0)
            {
                Console.WriteLine("SOAK RESULT: flat");
            }
            else
            {
                Console.WriteLine("SOAK RESULT: FAILED");
                failures.ForEach(f => Console.WriteLine("  - " + f));
                Environment.ExitCode = 1;
            }
        }

        private static int ReadSetting(string variable, string prompt, int defaultValue, string? trueText = null)
        {
            var text = Environment.GetEnvironmentVariable(variable);
            if (text == null && !Console.IsInputRedirected)
            {
                Console.Write($"{prompt} [{defaultValue}]: ");
                text = Console.ReadLine();
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return defaultValue;
            }
            if (trueText != null && text.Trim().Equals(trueText, StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
            return int.TryParse(text, out var value) ? value : defaultValue;
        }

        private static X509Certificate2 CreateCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(san.Build());
            using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            // SChannel can not use an ephemeral key as server credential.
            return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        }
    }
}
