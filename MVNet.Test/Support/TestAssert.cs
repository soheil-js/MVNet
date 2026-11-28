using Xunit.Sdk;

namespace MVNet.Test
{
    /// <summary>
    /// The assertions of the original console runner, kept with their exact failure messages.
    /// <para>
    /// They are reported as <see cref="XunitException"/> so that xUnit treats them like any other failed assertion.
    /// The type is named <c>TestAssert</c> instead of <c>Assert</c> because <c>Xunit.Assert</c> is imported by the
    /// test files, and two types named <c>Assert</c> in scope would be ambiguous.
    /// </para>
    /// </summary>
    internal static class TestAssert
    {
        public static void True(bool condition, string message)
        {
            if (!condition)
            {
                throw new XunitException(message);
            }
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new XunitException($"{message}: expected {expected}, got {actual}");
            }
        }

        public static async Task ThrowsAnyAsync<T>(Func<Task> action) where T : Exception
        {
            try
            {
                await action();
            }
            catch (T)
            {
                return;
            }
            catch (Exception ex)
            {
                throw new XunitException($"expected {typeof(T).Name} but got {ex.GetType().Name}: {ex.Message}");
            }

            throw new XunitException($"expected {typeof(T).Name} but no exception was thrown");
        }

        /// <summary>
        /// Fails when <paramref name="task"/> does not complete within <paramref name="timeout"/>, with a message
        /// that explains what the client is waiting for. Used by the tests that document a hang: they fail in
        /// seconds instead of blocking the suite forever.
        /// </summary>
        public static async Task CompletesWithin(Task task, TimeSpan timeout, string message)
        {
            var completed = await Task.WhenAny(task, Task.Delay(timeout));

            if (!ReferenceEquals(completed, task))
            {
                throw new XunitException(message);
            }

            await task;
        }

        /// <summary>
        /// Waits for the tasks and fails only when they do not finish at all. Exceptions are expected here: a
        /// disposed client must fail its requests instead of hanging them.
        /// </summary>
        public static async Task CompletesWithoutHanging(Task[] tasks, TimeSpan timeout, string message)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(timeout);
            }
            catch (TimeoutException)
            {
                throw new XunitException(message);
            }
            catch (Exception)
            {
                // At least one request failed, which is fine: the point of the test is that none of them hang.
            }
        }
    }
}
