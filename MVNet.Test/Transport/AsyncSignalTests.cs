using Xunit;

namespace MVNet.Test.Transport
{
    /// <summary>
    /// <c>AsyncSignal</c> wakes the HTTP/2 components that wait for flow-control windows, SETTINGS and free stream
    /// slots. A lost wake-up would stall a connection, so the edge cases are pinned down here.
    /// </summary>
    public sealed class AsyncSignalTests
    {
        private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(120);

        private static async Task AssertPendingAsync(Task task, string message)
            => Assert.True(!ReferenceEquals(await Task.WhenAny(task, Task.Delay(Short)), task), message);

        [Fact]
        public async Task Signal_BeforeTheWait_IsRemembered_AndConsumedByOneWaiter()
        {
            var signal = new AsyncSignal();
            signal.Signal();

            await signal.WaitAsync(default).WithinAsync("a signal that was raised before the wait was lost");

            await AssertPendingAsync(signal.WaitAsync(default), "one signal must wake only one waiter");
        }

        [Fact]
        public async Task SignalAll_WakesEveryCurrentWaiter()
        {
            var signal = new AsyncSignal();
            var waiters = Enumerable.Range(0, 10).Select(_ => signal.WaitAsync(default)).ToArray();

            await AssertPendingAsync(Task.WhenAll(waiters), "waiters completed without a signal");

            signal.SignalAll();

            await Task.WhenAll(waiters).WithinAsync("SignalAll did not wake every waiter");
        }

        [Fact]
        public async Task Signal_WakesExactlyOneWaiter()
        {
            var signal = new AsyncSignal();
            var waiters = Enumerable.Range(0, 3).Select(_ => signal.WaitAsync(default)).ToArray();

            signal.Signal();

            await Task.Delay(Short);

            Assert.Equal(1, waiters.Count(w => w.IsCompleted));
        }

        [Fact]
        public async Task SignalAll_WithoutWaiters_IsRemembered_SoALateWaiterDoesNotSleepThroughTheEvent()
        {
            var signal = new AsyncSignal();
            signal.SignalAll();

            await signal.WaitAsync(default).WithinAsync("a lost wake-up: the event happened before the wait started");
        }

        [Fact]
        public async Task CancelledWait_ThrowsOperationCanceled_AndDoesNotConsumeTheNextSignal()
        {
            var signal = new AsyncSignal();
            using var cts = new CancellationTokenSource();

            var cancelled = signal.WaitAsync(cts.Token);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);

            signal.Signal();

            await signal.WaitAsync(default).WithinAsync("a cancelled waiter swallowed the signal meant for the next one");
        }

        [Fact]
        public async Task WaitWithAnAlreadyCancelledToken_ReturnsACancelledTask()
        {
            var signal = new AsyncSignal();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await signal.WaitAsync(cts.Token));

            // The signal state must be untouched by the failed wait.
            await AssertPendingAsync(signal.WaitAsync(default), "an already cancelled wait must not raise the signal");
        }

        [Fact]
        public async Task ManySignalAllRounds_NeverLoseAWakeUp()
        {
            var signal = new AsyncSignal();

            for (int round = 0; round < 200; round++)
            {
                var waiter = signal.WaitAsync(default);
                signal.SignalAll();

                await waiter.WithinAsync($"round {round}: the waiter was not woken");
            }
        }
    }
}
