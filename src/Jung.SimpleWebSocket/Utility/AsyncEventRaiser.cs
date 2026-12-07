// This file is part of the Jung SimpleWebSocket project.
// The project is licensed under the MIT license.

using Jung.SimpleWebSocket.Delegates;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;

namespace Jung.SimpleWebSocket.Utility
{
    /// <summary>
    /// Helper class to raise an async event.
    /// </summary>
    internal class AsyncEventRaiser(ILogger? logger)
    {
        private readonly ILogger? _logger = logger;

        /// <summary>
        /// Helper method to raise an async event.
        /// </summary>
        /// <typeparam name="TEventArgs">The type of the event arguments.</typeparam>
        /// <param name="asyncEvent">The async event handler.</param>
        /// <param name="sender">The sender of the event.</param>
        /// <param name="e">The event arguments.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="eventName">Name of the parameter <paramref name="asyncEvent"/>. Supplied automatically by the compiler</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        internal async Task RaiseAsync<TEventArgs>(AsyncEventHandler<TEventArgs>? asyncEvent, object sender, TEventArgs e, CancellationToken cancellationToken, [CallerArgumentExpression(nameof(asyncEvent))] string? eventName = null) where TEventArgs : class
        {
            if (asyncEvent == null) return;

            var syncContext = SynchronizationContext.Current;
            var invocationList = asyncEvent.GetInvocationList();
            _logger?.LogDebug("Raise async event \"{EventName}\".", eventName);

            foreach (var handler in invocationList)
            {
                var asyncHandler = (AsyncEventHandler<TEventArgs>)handler;

                try
                {
                    // Currently we do not have the case that we need to post to a synchronization context.
                    // But in case we need it in the future, the code is here.
                    if (syncContext != null)
                    {
                        // Post to captured context but await the handler via a TaskCompletionSource
                        var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

                        syncContext.Post(state =>
                        {
                            try
                            {
                                var task = asyncHandler(sender, e, cancellationToken);
                                task.ContinueWith(t =>
                                {
                                    if (t.IsFaulted)
                                        tcs.TrySetException(t.Exception!.InnerExceptions);
                                    else if (t.IsCanceled)
                                        tcs.TrySetCanceled();
                                    else
                                        tcs.TrySetResult(null);
                                }, TaskScheduler.Default);
                            }
                            catch (Exception ex)
                            {
                                tcs.TrySetException(ex);
                            }
                        }, null);

                        await tcs.Task.ConfigureAwait(false);
                    }
                    else
                    {
                        // No synchronization context, just await the handler
                        await asyncHandler(sender, e, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error in \"{EventName}\" async event handler.", eventName);
                }
            }
        }

        /// <summary>
        /// Helper method to raise an event synchronously. Exceptions of the handlers are logged, so one failing handler does not stop the others.
        /// </summary>
        /// <remarks>
        /// This is called by the consumer of the connection's event queue, so events of one connection are raised one after another.
        /// </remarks>
        /// <typeparam name="TEventArgs">The type of the event arguments.</typeparam>
        /// <param name="event">The event handler</param>
        /// <param name="sender">The sender of the event.</param>
        /// <param name="e">The event arguments.</param>
        /// <param name="eventName">Name of the parameter <paramref name="event"/>. Supplied automatically by the compiler</param>
        internal void Raise<TEventArgs>(EventHandler<TEventArgs>? @event, object sender, TEventArgs e, [CallerArgumentExpression(nameof(@event))] string? eventName = null) where TEventArgs : class
        {
            if (@event == null) return;

            _logger?.LogDebug("Raise event \"{EventName}\".", eventName);

            foreach (var handler in @event.GetInvocationList())
            {
                try
                {
                    ((EventHandler<TEventArgs>)handler)(sender, e);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error in \"{EventName}\" event handler.", eventName);
                }
            }
        }

        /// <summary>
        /// Raises an event whose arguments carry a resource, such as a temp file. Without a subscriber nobody could release the resource, so it is discarded.
        /// </summary>
        /// <typeparam name="TEventArgs">The type of the event arguments.</typeparam>
        /// <param name="event">The event handler</param>
        /// <param name="sender">The sender of the event.</param>
        /// <param name="e">The event arguments.</param>
        /// <param name="discard">Releases the resource.</param>
        /// <param name="eventName">Name of the parameter <paramref name="event"/>. Supplied automatically by the compiler</param>
        internal void RaiseOrDiscard<TEventArgs>(EventHandler<TEventArgs>? @event, object sender, TEventArgs e, Func<ValueTask> discard, [CallerArgumentExpression(nameof(@event))] string? eventName = null) where TEventArgs : class
        {
            if (@event == null)
            {
                _logger?.LogDebug("No subscriber for \"{EventName}\", the message is discarded.", eventName);
                Discard(discard);
                return;
            }

            Raise(@event, sender, e, eventName);
        }

        /// <summary>
        /// Releases the resource of an event that is not raised. Errors are logged.
        /// </summary>
        /// <param name="discard">Releases the resource.</param>
        internal void Discard(Func<ValueTask> discard)
        {
            try
            {
                // The callbacks are synchronous, so this does not block.
                discard().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error discarding a message that nobody receives.");
            }
        }
    }
}
