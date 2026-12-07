// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Wrappers;
using NUnit.Framework;

namespace Jung.SimpleWebSocket.UnitTests
{
    public class PrefixedStreamTests
    {
        [Test]
        public async Task ReadAsync_SmallBuffers_ShouldServePrefixThenInner()
        {
            using var stream = new PrefixedStream(new byte[] { 1, 2, 3 }, new MemoryStream([4, 5]));
            var result = new List<byte>();
            var buffer = new byte[2];
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0) result.AddRange(buffer.Take(read));

            Assert.That(result, Is.EqualTo(new byte[] { 1, 2, 3, 4, 5 }));
        }

        [Test]
        public void Read_Synchronous_ShouldServePrefixThenInner()
        {
            using var stream = new PrefixedStream(new byte[] { 1 }, new MemoryStream([2]));
            var buffer = new byte[4];

            var first = stream.Read(buffer, 0, buffer.Length);
            var second = stream.Read(buffer, first, buffer.Length - first);

            Assert.That(buffer[..(first + second)], Is.EqualTo(new byte[] { 1, 2 }));
        }

        [Test]
        public async Task WriteAsync_ShouldGoToInnerStream()
        {
            var inner = new MemoryStream();
            using var stream = new PrefixedStream(new byte[] { 1 }, inner);

            await stream.WriteAsync(new byte[] { 9, 8 });

            Assert.That(inner.ToArray(), Is.EqualTo(new byte[] { 9, 8 }));
        }

        [Test]
        public async Task ReadAsync_EmptyPrefix_ShouldPassThrough()
        {
            using var stream = new PrefixedStream(ReadOnlyMemory<byte>.Empty, new MemoryStream([7, 7]));
            var buffer = new byte[8];

            var read = await stream.ReadAsync(buffer);

            Assert.That(read, Is.EqualTo(2));
        }
    }
}
