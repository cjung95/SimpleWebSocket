// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Exceptions;
using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Models.EventArguments;
using NUnit.Framework;
using System.Net;
using System.Reflection;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Tests of the shape of the public API and of the graceful disposal.
    /// </summary>
    [TestFixture]
    public class ApiSurfaceTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(5);

        private static readonly Assembly _library = typeof(SimpleWebSocketServer).Assembly;

        private static SimpleWebSocketServer StartServer()
        {
            var server = new SimpleWebSocketServer(new SimpleWebSocketServerOptions { LocalIpAddress = IPAddress.Loopback, Port = 0 });
            server.Start();
            return server;
        }

        private static SimpleWebSocketClient CreateClient(int port) =>
            new(new SimpleWebSocketClientOptions { IPAddress = IPAddress.Loopback, Port = port });

        [TestCase(typeof(SimpleWebSocketServer))]
        [TestCase(typeof(SimpleWebSocketClient))]
        [TestCase(typeof(WebSocketServerClient))]
        public void EndpointClasses_AreSealed(Type type)
        {
            Assert.That(type.IsSealed, Is.True);
        }

        [Test]
        public void EventArguments_AreSealed()
        {
            var types = _library.GetExportedTypes()
                .Where(type => type.Namespace == typeof(ClientConnectedArgs).Namespace && !type.IsAbstract)
                .ToList();

            Assert.That(types, Is.Not.Empty);
            Assert.That(types.Where(type => !type.IsSealed).Select(type => type.Name), Is.Empty);
        }

        [Test]
        public void PublicApi_HasNoNullableCancellationTokens()
        {
            var bindingFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            var offenders = _library.GetExportedTypes()
                .SelectMany(type => type.GetMethods(bindingFlags).Where(method => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly))
                .Where(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(CancellationToken?)))
                .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
                .ToList();

            Assert.That(offenders, Is.Empty);
        }

        [Test]
        public void PublicApi_HasNoProtectedFields()
        {
            var bindingFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            var offenders = _library.GetExportedTypes()
                .SelectMany(type => type.GetFields(bindingFlags))
                .Where(field => field.IsFamily || field.IsFamilyOrAssembly)
                .Select(field => $"{field.DeclaringType!.Name}.{field.Name}")
                .ToList();

            Assert.That(offenders, Is.Empty);
        }

        [Test]
        public void GetClientById_UnknownId_ThrowsClientNotFoundException()
        {
            using var server = StartServer();

            var exception = Assert.Throws<ClientNotFoundException>(() => server.GetClientById("nobody"));

            Assert.That(exception, Is.InstanceOf<WebSocketServerException>());
        }

        [Test]
        public void ExceptionHierarchy_DerivesFromLibraryBaseTypes()
        {
            Assert.That(typeof(ClientNotFoundException).IsAssignableTo(typeof(SimpleWebSocketException)), Is.True);
            Assert.That(typeof(ClientIdAlreadyExistsException).IsAssignableTo(typeof(WebSocketServerException)), Is.True);
            Assert.That(typeof(WebSocketConnectionException).IsAssignableTo(typeof(SimpleWebSocketException)), Is.True);
        }

        [Test]
        public async Task ConnectedAt_RealConnection_IsRecentUtcTime()
        {
            await using var server = StartServer();
            var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, args) => connected.TrySetResult(args.ClientId);
            var before = DateTime.UtcNow;

            await using var client = CreateClient(server.Port);
            await client.ConnectAsync();
            var serverSide = server.GetClientById(await connected.Task.WaitAsync(_wait));

            Assert.That(serverSide.ConnectedAt, Is.InRange(before.AddSeconds(-1), DateTime.UtcNow));
            Assert.That(serverSide.ConnectedAt.Kind, Is.EqualTo(DateTimeKind.Utc));
        }

        [Test]
        public async Task Client_DisposeAsync_ClosesGracefullyAndCanBeCalledTwice()
        {
            await using var server = StartServer();
            var disconnected = new TaskCompletionSource<ClientDisconnectedArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientDisconnected += (_, args) => disconnected.TrySetResult(args);

            var client = CreateClient(server.Port);
            await client.ConnectAsync();

            await client.DisposeAsync();
            await client.DisposeAsync();

            var args = await disconnected.Task.WaitAsync(_wait);
            Assert.That(args, Is.Not.Null);
            Assert.That(client.IsConnected, Is.False);
        }

        [Test]
        public async Task Server_DisposeAsync_ClosesConnectedClients()
        {
            var server = StartServer();
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, _) => connected.TrySetResult();

            await using var client = CreateClient(server.Port);
            var disconnected = new TaskCompletionSource<DisconnectedArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += (_, args) => disconnected.TrySetResult(args);
            await client.ConnectAsync();
            await connected.Task.WaitAsync(_wait);

            await server.DisposeAsync();
            await server.DisposeAsync();

            Assert.That(await disconnected.Task.WaitAsync(_wait), Is.Not.Null);
            Assert.That(server.Disposed, Is.True);
            Assert.That(server.ClientCount, Is.EqualTo(0));
        }
    }
}
