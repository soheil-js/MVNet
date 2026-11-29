namespace MVNet
{
    /// <summary>
    /// A small asynchronous latch used to wake up the components that are waiting for other actors of a
    /// connection (flow control windows, settings, free stream slots).
    /// Unlike <see cref="SemaphoreSlim"/> it supports waking every waiter, which is required for HTTP/2: a
    /// WINDOW_UPDATE on the connection window may unblock any number of streams.
    /// </summary>
    internal sealed class AsyncSignal
    {
        private readonly object sync = new();
        private readonly List<TaskCompletionSource> waiters = new();
        private bool signaled;

        /// <summary>
        /// Waits for the next signal. The wait is cancelled (without consuming the signal) if
        /// <paramref name="cancellationToken"/> is cancelled.
        /// </summary>
        public Task WaitAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            TaskCompletionSource completionSource;

            lock (sync)
            {
                if (signaled)
                {
                    signaled = false;
                    return Task.CompletedTask;
                }

                completionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add(completionSource);
            }

            return WaitCoreAsync(completionSource, cancellationToken);
        }

        private async Task WaitCoreAsync(TaskCompletionSource completionSource, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(
                static state => ((TaskCompletionSource)state!).TrySetCanceled(),
                completionSource);

            try
            {
                await completionSource.Task.ConfigureAwait(false);
            }
            finally
            {
                bool removed;
                lock (sync)
                {
                    removed = waiters.Remove(completionSource);
                }

                // The waiter went away before it was woken up: keep the signal for the next caller instead of
                // losing it (which would stall the connection).
                if (removed && !cancellationToken.IsCancellationRequested)
                {
                    lock (sync)
                    {
                        signaled = true;
                    }
                }
            }
        }

        /// <summary>
        /// Wakes every current waiter. Waiters that arrive later have to wait for the next signal.
        /// </summary>
        public void SignalAll()
        {
            TaskCompletionSource[] pending;

            lock (sync)
            {
                if (waiters.Count == 0)
                {
                    // Remember the signal: without this, a waiter that registers right after this call sleeps
                    // through the event it was supposed to observe (a lost wakeup) until its own timeout fires.
                    signaled = true;
                    return;
                }

                pending = waiters.ToArray();
                waiters.Clear();
            }

            foreach (var waiter in pending)
            {
                waiter.TrySetResult();
            }
        }

        /// <summary>
        /// Wakes one waiter, or remembers the signal for the next one.
        /// </summary>
        public void Signal()
        {
            TaskCompletionSource? waiter = null;

            lock (sync)
            {
                if (waiters.Count > 0)
                {
                    waiter = waiters[0];
                    waiters.RemoveAt(0);
                }
                else
                {
                    signaled = true;
                }
            }

            waiter?.TrySetResult();
        }
    }
}
