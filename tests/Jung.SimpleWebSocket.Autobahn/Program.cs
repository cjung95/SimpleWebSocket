// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket;
using Jung.SimpleWebSocket.Models;
using System.Net;

// Echo endpoints for the Autobahn TestSuite (see README.md in this folder).
//   server [port]       Echo server (default port 9002) for the fuzzingclient mode of the TestSuite.
//   client [host:port]  Runs every case of a TestSuite in fuzzingserver mode (default localhost:9001) with our client.

const string agent = "Jung.SimpleWebSocket";

// Autobahn sends messages up to 16 MiB. The limits are raised so that they do not hide the behavior that is being tested.
static void RaiseLimits(SimpleWebSocketBaseOptions options)
{
    options.MaxTextBytes = 32L * 1024 * 1024;
    options.MaxMessageBytes = 32L * 1024 * 1024;
    options.ChunkSize = 64 * 1024;
}

var mode = args.Length > 0 ? args[0] : "";
switch (mode)
{
    case "server":
        await RunServerAsync(args.Length > 1 ? int.Parse(args[1]) : 9002);
        break;
    case "client":
        return await RunClientAsync(args.Length > 1 ? args[1] : "localhost:9001");
    default:
        Console.WriteLine("Usage: Jung.SimpleWebSocket.Autobahn server [port] | client [host:port]");
        return 2;
}

return 0;

static async Task RunServerAsync(int port)
{
    var options = new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Any, Port = port };
    RaiseLimits(options);

    await using var server = new SimpleWebSocketServer(options);
    server.MessageReceived += async (_, e) =>
    {
        try { await server.GetClientById(e.ClientId).SendTextMessageAsync(e.Message); }
        catch (Exception exception) { Console.WriteLine($"Echo of a text message failed: {exception.Message}"); }
    };
    server.BinaryMessageReceived += async (_, e) =>
    {
        try { await server.GetClientById(e.ClientId).SendBinaryDataAsync(e.Message); }
        catch (Exception exception) { Console.WriteLine($"Echo of a binary message failed: {exception.Message}"); }
    };
    server.Start();
    Console.WriteLine($"Echo server listening on port {server.Port}. Press Ctrl+C to stop.");

    var stop = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
    await stop.Task;
}

async Task<int> RunClientAsync(string endpoint)
{
    var parts = endpoint.Split(':');
    var host = parts[0];
    var port = parts.Length > 1 ? int.Parse(parts[1]) : 9001;

    var caseCount = await GetCaseCountAsync(host, port);
    Console.WriteLine($"The TestSuite has {caseCount} cases.");

    var failed = 0;
    for (var testCase = 1; testCase <= caseCount; testCase++)
    {
        try
        {
            await RunCaseAsync(host, port, $"/runCase?case={testCase}&agent={agent}", echo: true);
        }
        catch (Exception exception)
        {
            failed++;
            Console.WriteLine($"Case {testCase}: {exception.GetType().Name}: {exception.Message}");
        }

        if (testCase % 50 == 0)
        {
            Console.WriteLine($"{testCase}/{caseCount} cases done.");
        }
    }

    await RunCaseAsync(host, port, $"/updateReports?agent={agent}", echo: false);
    Console.WriteLine($"Done. {failed} cases ended with an exception on the client (the verdicts are in the report).");
    return 0;
}

async Task<int> GetCaseCountAsync(string host, int port)
{
    var count = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var client = CreateClient(host, port, "/getCaseCount");
    await using (client)
    {
        client.MessageReceived += (_, e) => count.TrySetResult(int.Parse(e.Message));
        await RunConnectionAsync(client, echo: false);
    }
    return await count.Task.WaitAsync(TimeSpan.FromSeconds(5));
}

async Task RunCaseAsync(string host, int port, string path, bool echo)
{
    await using var client = CreateClient(host, port, path);
    if (echo)
    {
        client.MessageReceived += async (_, e) =>
        {
            try { await client.SendTextMessageAsync(e.Message); } catch (Exception) { /* The case may have closed the connection. */ }
        };
        client.BinaryMessageReceived += async (_, e) =>
        {
            try { await client.SendBinaryDataAsync(e.Message); } catch (Exception) { /* The case may have closed the connection. */ }
        };
    }
    await RunConnectionAsync(client, echo);
}

static SimpleWebSocketClient CreateClient(string host, int port, string path)
{
    var options = new SimpleWebSocketClientOptions { HostName = host, Port = port, RequestPath = path };
    RaiseLimits(options);
    return new SimpleWebSocketClient(options);
}

static async Task RunConnectionAsync(SimpleWebSocketClient client, bool echo)
{
    var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.Disconnected += (_, _) => disconnected.TrySetResult();
    await client.ConnectAsync();
    // The TestSuite ends every case by closing the connection (or by a timeout of its own).
    await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(echo ? 120 : 10));
}
