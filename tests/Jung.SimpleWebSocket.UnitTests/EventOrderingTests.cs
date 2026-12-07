// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Models;
using Jung.SimpleWebSocket.Utility;
using NUnit.Framework;
using System.Net;
using System.Security.Cryptography;

namespace Jung.SimpleWebSocket.UnitTests
{
    /// <summary>
    /// Tests for the ordered event delivery and the serialisation of sends.
    /// </summary>
    [TestFixture]
    public class EventOrderingTests
    {
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(20);

        #region ConnectionEventQueue

        [Test]
        public async Task Queue_ItemsRunInOrder()
        {
            var queue = new ConnectionEventQueue(4, null);
            var results = new List<int>();

            for (var i = 0; i < 500; i++)
            {
                var value = i;
                await queue.EnqueueAsync(() => results.Add(value), CancellationToken.None);
            }
            queue.Complete();
            await queue.Completion.WaitAsync(_wait);

            Assert.That(results, Is.EqualTo(Enumerable.Range(0, 500)));
        }

        [Test]
        public async Task Queue_Full_EnqueueWaitsUntilConsumerContinues()
        {
            var queue = new ConnectionEventQueue(2, null);
            var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var count = 0;

            // The consumer blocks in the first item. Two more items fill the queue.
            await queue.EnqueueAsync(() => { started.TrySetResult(); release.Wait(_wait); Interlocked.Increment(ref count); }, CancellationToken.None);
            await started.Task.WaitAsync(_wait);
            await queue.EnqueueAsync(() => Interlocked.Increment(ref count), CancellationToken.None);

            var third = queue.EnqueueAsync(() => Interlocked.Increment(ref count), CancellationToken.None).AsTask();
            var fourth = queue.EnqueueAsync(() => Interlocked.Increment(ref count), CancellationToken.None);
            await Task.Delay(200);
            Assert.That(third.IsCompleted && fourth.IsCompleted, Is.False, "The queue should be full");

            release.Set();
            await third.WaitAsync(_wait);
            await fourth.AsTask().WaitAsync(_wait);
            queue.Complete();
            await queue.Completion.WaitAsync(_wait);

            Assert.That(count, Is.EqualTo(4));
        }

        [Test]
        public async Task Queue_FullAndCancelled_EnqueueThrows()
        {
            var queue = new ConnectionEventQueue(2, null);
            var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await queue.EnqueueAsync(() => { started.TrySetResult(); release.Wait(_wait); }, CancellationToken.None);
            await started.Task.WaitAsync(_wait);
            await queue.EnqueueAsync(() => { }, CancellationToken.None);

            using var cts = new CancellationTokenSource(100);
            Assert.That(async () => await queue.EnqueueAsync(() => { }, cts.Token), Throws.InstanceOf<OperationCanceledException>());

            release.Set();
            queue.Complete();
            await queue.Completion.WaitAsync(_wait);
        }

        [Test]
        public async Task Queue_AfterBeginClose_EnqueueDoesNotBlock()
        {
            var queue = new ConnectionEventQueue(1, null);
            var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var results = new List<int>();
            await queue.EnqueueAsync(() => { started.TrySetResult(); release.Wait(_wait); }, CancellationToken.None);
            await started.Task.WaitAsync(_wait);
            await queue.EnqueueAsync(() => results.Add(1), CancellationToken.None);

            queue.BeginClose();
            await queue.EnqueueAsync(() => results.Add(2), CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            queue.Complete();

            release.Set();
            await queue.Completion.WaitAsync(_wait);
            Assert.That(results, Is.EqualTo(new[] { 1, 2 }));
        }

        [Test]
        public async Task Queue_ThrowingItem_DoesNotStopConsumer()
        {
            var queue = new ConnectionEventQueue(4, null);
            var results = new List<int>();

            await queue.EnqueueAsync(() => results.Add(1), CancellationToken.None);
            await queue.EnqueueAsync(() => throw new InvalidOperationException("expected"), CancellationToken.None);
            await queue.EnqueueAsync(() => results.Add(3), CancellationToken.None);
            queue.Complete();
            await queue.Completion.WaitAsync(_wait);

            Assert.That(results, Is.EqualTo(new[] { 1, 3 }));
        }

        [Test]
        public async Task Queue_Complete_DrainsRemainingItemsAndIgnoresLaterOnes()
        {
            var queue = new ConnectionEventQueue(10, null);
            var results = new List<int>();
            for (var i = 0; i < 5; i++)
            {
                var value = i;
                await queue.EnqueueAsync(() => results.Add(value), CancellationToken.None);
            }

            queue.Complete();
            await queue.EnqueueAsync(() => results.Add(99), CancellationToken.None);
            await queue.Completion.WaitAsync(_wait);

            Assert.That(results, Is.EqualTo(Enumerable.Range(0, 5)));
        }

        #endregion

        #region End to end

        private static SimpleWebSocketServer StartServer(int queueCapacity = 4)
        {
            var server = new SimpleWebSocketServer(new SimpleWebSocketServerOptions
            {
                LocalIpAddress = IPAddress.Loopback,
                Port = 0,
                EventQueueCapacity = queueCapacity
            });
            server.Start();
            return server;
        }

        private static SimpleWebSocketClient CreateClient(int port, int queueCapacity = 4, int sendFileBufferSize = 8192) =>
            new(new SimpleWebSocketClientOptions
            {
                IPAddress = IPAddress.Loopback,
                Port = port,
                EventQueueCapacity = queueCapacity,
                SendFileBufferSize = sendFileBufferSize
            });

        [Test]
        public async Task Messages_ClientToServer_ArriveInOrder()
        {
            using var server = StartServer();
            var received = new List<int>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, args) =>
            {
                received.Add(int.Parse(args.Message));
                if (received.Count == 1000) done.TrySetResult();
            };

            using var client = CreateClient(server.Port);
            await client.ConnectAsync();
            for (var i = 0; i < 1000; i++) await client.SendTextMessageAsync(i.ToString());

            await done.Task.WaitAsync(_wait);
            Assert.That(received, Is.EqualTo(Enumerable.Range(0, 1000)));
        }

        [Test]
        public async Task Messages_ServerToClient_ArriveInOrder()
        {
            using var server = StartServer();
            using var client = CreateClient(server.Port);
            var received = new List<int>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.MessageReceived += (_, args) =>
            {
                received.Add(int.Parse(args.Message));
                if (received.Count == 1000) done.TrySetResult();
            };
            var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, args) => connected.TrySetResult(args.ClientId);

            await client.ConnectAsync();
            var serverSide = server.GetClientById(await connected.Task.WaitAsync(_wait));
            for (var i = 0; i < 1000; i++) await serverSide.SendTextMessageAsync(i.ToString());

            await done.Task.WaitAsync(_wait);
            Assert.That(received, Is.EqualTo(Enumerable.Range(0, 1000)));
        }

        [Test]
        public async Task SlowHandler_DoesNotReorderMessages()
        {
            using var server = StartServer();
            var received = new List<int>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.MessageReceived += (_, args) =>
            {
                var value = int.Parse(args.Message);
                if (value % 10 == 0) Thread.Sleep(10);
                received.Add(value);
                if (received.Count == 200) done.TrySetResult();
            };

            using var client = CreateClient(server.Port);
            await client.ConnectAsync();
            for (var i = 0; i < 200; i++) await client.SendTextMessageAsync(i.ToString());

            await done.Task.WaitAsync(_wait);
            Assert.That(received, Is.EqualTo(Enumerable.Range(0, 200)));
        }

        [Test]
        public async Task ConcurrentFileAndTextSends_PeerReceivesValidMessages()
        {
            const int fileSenders = 4;
            const int textSenders = 4;
            const int textsPerSender = 50;

            var file = Path.Combine(Path.GetTempPath(), $"wstest_{Guid.NewGuid():N}.bin");
            var content = RandomNumberGenerator.GetBytes(300 * 1024);
            await File.WriteAllBytesAsync(file, content);
            try
            {
                using var server = StartServer(queueCapacity: 100);
                var texts = new List<string>();
                var files = new List<byte[]>();
                var disconnected = 0;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void CheckDone()
                {
                    if (texts.Count == textSenders * textsPerSender && files.Count == fileSenders) done.TrySetResult();
                }
                server.MessageReceived += (_, args) => { lock (texts) { texts.Add(args.Message); CheckDone(); } };
                server.BinaryMessageReceived += (_, args) => { lock (texts) { files.Add(args.Message); CheckDone(); } };
                server.ClientDisconnected += (_, _) => Interlocked.Increment(ref disconnected);

                using var client = CreateClient(server.Port, sendFileBufferSize: 4096);
                await client.ConnectAsync();

                var tasks = new List<Task>();
                for (var f = 0; f < fileSenders; f++)
                    tasks.Add(Task.Run(() => client.SendFileAsync(file)));
                for (var t = 0; t < textSenders; t++)
                {
                    var sender = t;
                    tasks.Add(Task.Run(async () =>
                    {
                        for (var i = 0; i < textsPerSender; i++) await client.SendTextMessageAsync($"{sender}:{i}");
                    }));
                }
                await Task.WhenAll(tasks).WaitAsync(_wait);
                await done.Task.WaitAsync(_wait);

                Assert.That(disconnected, Is.EqualTo(0), "A protocol violation would have disconnected the client");
                Assert.That(files, Has.Count.EqualTo(fileSenders));
                Assert.That(files, Has.All.EqualTo(content));
                Assert.That(texts.Distinct().Count(), Is.EqualTo(textSenders * textsPerSender));
                for (var t = 0; t < textSenders; t++)
                {
                    var own = texts.Where(x => x.StartsWith($"{t}:")).Select(x => int.Parse(x[(x.IndexOf(':') + 1)..])).ToList();
                    Assert.That(own, Is.EqualTo(Enumerable.Range(0, textsPerSender)), "Texts of one sender stay in order");
                }
            }
            finally
            {
                File.Delete(file);
            }
        }

        [Test]
        public async Task Client_ServerCloses_DisconnectedIsRaisedLast()
        {
            const int count = 50;
            using var server = StartServer();
            using var client = CreateClient(server.Port);
            var events = new List<string>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.MessageReceived += (_, args) => { lock (events) events.Add(args.Message); };
            client.Disconnected += (_, _) => { lock (events) events.Add("disconnected"); done.TrySetResult(); };
            var connected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, args) => connected.TrySetResult(args.ClientId);

            await client.ConnectAsync();
            var serverSide = server.GetClientById(await connected.Task.WaitAsync(_wait));
            for (var i = 0; i < count; i++) await serverSide.SendTextMessageAsync(i.ToString());
            await server.CloseClientConnectionAsync(serverSide);

            await done.Task.WaitAsync(_wait);
            await Task.Delay(200);
            lock (events)
            {
                Assert.That(events, Has.Count.EqualTo(count + 1));
                Assert.That(events.Last(), Is.EqualTo("disconnected"));
                Assert.That(events.Take(count), Is.EqualTo(Enumerable.Range(0, count).Select(i => i.ToString())));
            }
        }

        [Test]
        public async Task Server_ClientDisconnects_ClientDisconnectedIsRaisedLast()
        {
            const int count = 50;
            using var server = StartServer();
            var events = new List<string>();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ClientConnected += (_, _) => { lock (events) events.Add("connected"); };
            server.MessageReceived += (_, args) => { lock (events) events.Add(args.Message); };
            server.ClientDisconnected += (_, _) => { lock (events) events.Add("disconnected"); done.TrySetResult(); };

            using var client = CreateClient(server.Port);
            await client.ConnectAsync();
            for (var i = 0; i < count; i++) await client.SendTextMessageAsync(i.ToString());
            await client.DisconnectAsync();

            await done.Task.WaitAsync(_wait);
            await Task.Delay(200);
            lock (events)
            {
                Assert.That(events, Has.Count.EqualTo(count + 2));
                Assert.That(events.First(), Is.EqualTo("connected"), "ClientConnected comes before the first message");
                Assert.That(events.Last(), Is.EqualTo("disconnected"));
                Assert.That(events.Skip(1).Take(count), Is.EqualTo(Enumerable.Range(0, count).Select(i => i.ToString())));
            }
        }

        [Test]
        public void EventQueueCapacity_LessThanOne_Throws()
        {
            Assert.That(() => new SimpleWebSocketServerOptions { EventQueueCapacity = 0 }, Throws.InstanceOf<ArgumentOutOfRangeException>());
        }

        #endregion
    }
}
