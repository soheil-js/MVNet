using Xunit.Sdk;

namespace MVNet.Test
{
    /// <summary>
    /// Shared helpers of the health suite: generous-but-finite waits, so a regression turns into a failing test
    /// within seconds instead of a hung test run.
    /// </summary>
    internal static class TestSupport
    {
        /// <summary>
        /// The upper bound for any scenario that is expected to finish quickly. Healthy scenarios take milliseconds;
        /// the bound only exists so that a deadlock is reported as a failure.
        /// </summary>
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Polls <paramref name="condition"/> until it is true. Used instead of fixed sleeps whenever a test has to
        /// wait for the other side (a server that closes a socket, a connection that is being disposed).
        /// </summary>
        public static async Task UntilAsync(Func<bool> condition, string failureMessage, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));

            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new XunitException(failureMessage);
                }

                await Task.Delay(10);
            }
        }

        /// <summary>
        /// Awaits <paramref name="task"/> and fails with <paramref name="message"/> if it does not finish in time.
        /// A <see cref="TimeoutException"/> thrown by the awaited task itself is not mistaken for the bound: it
        /// flows to the caller unchanged, because tests assert on it.
        /// </summary>
        public static async Task<T> WithinAsync<T>(this Task<T> task, string message, TimeSpan? timeout = null)
        {
            await WaitForAsync(task, message, timeout);

            return await task;
        }

        public static async Task WithinAsync(this Task task, string message, TimeSpan? timeout = null)
        {
            await WaitForAsync(task, message, timeout);
            await task;
        }

        private static async Task WaitForAsync(Task task, string message, TimeSpan? timeout)
        {
            using var cts = new CancellationTokenSource();
            var finished = await Task.WhenAny(task, Task.Delay(timeout ?? Timeout, cts.Token));

            if (!ReferenceEquals(finished, task))
            {
                throw new XunitException(message);
            }

            cts.Cancel();
        }
    }
}
