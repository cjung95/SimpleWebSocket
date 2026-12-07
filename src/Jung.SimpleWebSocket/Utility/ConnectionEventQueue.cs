// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace Jung.SimpleWebSocket.Utility
{
    /// <summary>
    /// An ordered event queue of a single connection. Items are executed one after another by a single consumer task.
    /// </summary>
    /// <remarks>
    /// The number of waiting items is limited by the capacity. A full queue makes <see cref="EnqueueAsync"/> wait, which gives
    /// backpressure to the receive loop. After <see cref="BeginClose"/> the limit no longer applies, so the final event can always be queued.
    /// </remarks>
    internal sealed class ConnectionEventQueue
    {
        private readonly Channel<Action> _channel = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
        private readonly SemaphoreSlim _capacity;
        private readonly ILogger? _logger;

        /// <summary>
        /// A flag indicating whether the queue is closing.
        /// <para>0 = false, 1 = true</para>
        /// </summary>
        private int _closing;

        /// <summary>
        /// Initializes a new instance of the <see cref="ConnectionEventQueue"/> class and starts its consumer.
        /// </summary>
        /// <param name="capacity">The maximum number of waiting items while the queue is open.</param>
        /// <param name="logger">A logger to write internal log messages.</param>
        internal ConnectionEventQueue(int capacity, ILogger? logger)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
            _capacity = new SemaphoreSlim(capacity, int.MaxValue);
            _logger = logger;
            Completion = Task.Run(ConsumeAsync);
        }

        /// <summary>
        /// Gets a task that completes when the queue is completed and every item has been executed.
        /// </summary>
        internal Task Completion { get; }

        /// <summary>
        /// Adds an item to the queue. Waits while the queue is full, unless the queue is closing.
        /// </summary>
        /// <param name="item">The item to execute.</param>
        /// <param name="cancellationToken">A token to cancel the wait for free capacity.</param>
        /// <returns>A task that completes when the item is queued. Its result is <see langword="false"/> if the queue is already completed and the item was dropped.</returns>
        internal async ValueTask<bool> EnqueueAsync(Action item, CancellationToken cancellationToken)
        {
            var acquired = false;
            if (Volatile.Read(ref _closing) == 0)
            {
                await _capacity.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
            }

            // While closing no slot is taken. The consumer still releases one per item, which only raises the count.
            if (_channel.Writer.TryWrite(item))
            {
                return true;
            }

            if (acquired)
            {
                _capacity.Release();
            }
            return false;
        }

        /// <summary>
        /// Lets later items skip the capacity limit.
        /// </summary>
        internal void BeginClose() => Interlocked.Exchange(ref _closing, 1);

        /// <summary>
        /// Completes the queue. Items that are already queued are still executed.
        /// </summary>
        internal void Complete()
        {
            BeginClose();
            _channel.Writer.TryComplete();
        }

        private async Task ConsumeAsync()
        {
            await foreach (var item in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    item();
                }
                catch (Exception exception)
                {
                    _logger?.LogError(exception, "Error in an event handler.");
                }
                finally
                {
                    _capacity.Release();
                }
            }
        }
    }
}
