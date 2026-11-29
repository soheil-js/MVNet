using System.Globalization;

namespace MVNet.Helpers
{
    /// <summary>
    /// Turns an inactivity period into a bounded asynchronous wait without ever hiding the cancellation a caller
    /// asked for.
    /// <para>
    /// Every timeout of the library is enforced through this class, so the two failure modes stay distinguishable
    /// everywhere: a cancelled <see cref="CancellationToken"/> surfaces as <see cref="OperationCanceledException"/>
    /// with that token, while a wait that only ran out of time surfaces as <see cref="TimeoutException"/>.
    /// </para>
    /// </summary>
    internal static class AsyncTimeouts
    {
        /// <summary>
        /// A timeout is disabled by <see cref="Timeout.InfiniteTimeSpan"/>, by <see cref="TimeSpan.Zero"/> and by any
        /// negative value. This is how every timeout property of the library is switched off explicitly.
        /// </summary>
        public static bool IsEnabled(TimeSpan timeout)
            => timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;

        /// <summary>
        /// Runs one I/O operation with <paramref name="timeout"/> as its upper bound.
        /// </summary>
        public static async ValueTask<T> RunAsync<T>(Func<CancellationToken, ValueTask<T>> operation,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!IsEnabled(timeout))
            {
                return await operation(cancellationToken).ConfigureAwait(false);
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            try
            {
                return await operation(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(Describe(timeout), ex);
            }
            catch (IOException ex) when (!cancellationToken.IsCancellationRequested &&
                                          timeoutSource.IsCancellationRequested &&
                                          ex.InnerException is OperationCanceledException)
            {
                // Some stream implementations report the cancellation of an internal read as an IOException.
                throw new TimeoutException(Describe(timeout), ex);
            }
        }

        /// <summary>
        /// Runs one I/O operation without a result with <paramref name="timeout"/> as its upper bound.
        /// </summary>
        public static async ValueTask RunAsync(Func<CancellationToken, ValueTask> operation, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            if (!IsEnabled(timeout))
            {
                await operation(cancellationToken).ConfigureAwait(false);
                return;
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            try
            {
                await operation(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(Describe(timeout), ex);
            }
            catch (IOException ex) when (!cancellationToken.IsCancellationRequested &&
                                          timeoutSource.IsCancellationRequested &&
                                          ex.InnerException is OperationCanceledException)
            {
                throw new TimeoutException(Describe(timeout), ex);
            }
        }

        /// <summary>
        /// The message of a timeout, which names the period that elapsed so every timeout of the library can be told
        /// apart from the others.
        /// </summary>
        public static string Describe(TimeSpan timeout)
            => string.Create(CultureInfo.InvariantCulture,
                $"The operation timed out: no I/O progress was made within {timeout.TotalMilliseconds:0} ms.");
    }
}
