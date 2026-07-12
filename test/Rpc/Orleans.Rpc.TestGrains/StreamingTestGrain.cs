using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Orleans;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    /// <summary>
    /// Streaming probe grain: producers record their progress, cancellation observation and
    /// finally-block execution in static per-key state that outlives the activation, so tests
    /// can verify server-side enumerator lifecycle from the client.
    /// </summary>
    public class StreamingTestGrain : Grain, IStreamingTestGrain
    {
        public sealed class Tracking
        {
            public int YieldCount;
            public volatile bool Started;
            public volatile bool FinallyRan;
            public volatile bool CancellationObserved;
            public TaskCompletionSource<bool> Release { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public static readonly ConcurrentDictionary<string, Tracking> TrackingByKey = new();

        private static Tracking GetTracking(string key) => TrackingByKey.GetOrAdd(key, _ => new Tracking());

        public IAsyncEnumerable<int> Counted(int count) => CountedCore(count);

        private static async IAsyncEnumerable<int> CountedCore(int count)
        {
            await Task.CompletedTask;
            for (var i = 0; i < count; i++)
            {
                yield return i;
            }
        }

        public IAsyncEnumerable<int> Overloaded(int count) => SingletonCore(1000 + count);

        public IAsyncEnumerable<int> Overloaded(int a, int b) => SingletonCore(2000 + a + b);

        private static async IAsyncEnumerable<int> SingletonCore(int value)
        {
            await Task.CompletedTask;
            yield return value;
        }

        public IAsyncEnumerable<int> CountedTracked(string trackingKey, int count) => CountedTrackedCore(trackingKey, count);

        private static async IAsyncEnumerable<int> CountedTrackedCore(string trackingKey, int count)
        {
            var tracking = GetTracking(trackingKey);
            await Task.CompletedTask;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    Interlocked.Increment(ref tracking.YieldCount);
                    yield return i;
                }
            }
            finally
            {
                tracking.FinallyRan = true;
            }
        }

        public IAsyncEnumerable<int> CountedWithDelay(int count, int delayMs) => CountedWithDelayCore(count, delayMs);

        private static async IAsyncEnumerable<int> CountedWithDelayCore(int count, int delayMs)
        {
            for (var i = 0; i < count; i++)
            {
                // Deliberately not cancellable: the server-kill test relies on a producer
                // that cannot be hurried along by the deactivation teardown.
                await Task.Delay(delayMs);
                yield return i;
            }
        }

        public IAsyncEnumerable<int> NonCooperativeWait(string trackingKey) =>
            NonCooperativeWaitCore(trackingKey);

        private static async IAsyncEnumerable<int> NonCooperativeWaitCore(string trackingKey)
        {
            var tracking = GetTracking(trackingKey);
            tracking.Started = true;
            try
            {
                // Deliberately ignore the enumeration token. The lifecycle regression needs
                // cleanup to remain pending until the test releases it explicitly.
                await tracking.Release.Task;
                yield return 0;
            }
            finally
            {
                tracking.FinallyRan = true;
            }
        }

        public IAsyncEnumerable<StreamPayload> Payloads(int count) => PayloadsCore(count);

        private static async IAsyncEnumerable<StreamPayload> PayloadsCore(int count)
        {
            await Task.CompletedTask;
            for (var i = 0; i < count; i++)
            {
                yield return new StreamPayload(i, $"payload-{i}");
            }
        }

        public IAsyncEnumerable<string> Empty() => EmptyCore();

        private static async IAsyncEnumerable<string> EmptyCore()
        {
            await Task.CompletedTask;
            yield break;
        }

        public IAsyncEnumerable<int> FailAfter(string trackingKey, int count) => FailAfterCore(trackingKey, count);

        private static async IAsyncEnumerable<int> FailAfterCore(string trackingKey, int count)
        {
            var tracking = GetTracking(trackingKey);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    // Force each item to complete asynchronously so items travel one per poll
                    // and are all delivered before the fault (a synchronous throw inside a
                    // batch window discards that window's items, matching Orleans).
                    await Task.Yield();
                    Interlocked.Increment(ref tracking.YieldCount);
                    yield return i;
                }

                await Task.Yield();
                throw new InvalidOperationException($"FailAfter({count}) deliberate failure");
            }
            finally
            {
                tracking.FinallyRan = true;
            }
        }

        public IAsyncEnumerable<int> Endless(string trackingKey, int delayMs) => EndlessCore(trackingKey, delayMs);

        public IAsyncEnumerable<int> SecuredNumbers(string trackingKey) => EndlessCore(trackingKey, 10);

        private static async IAsyncEnumerable<int> EndlessCore(
            string trackingKey,
            int delayMs,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var tracking = GetTracking(trackingKey);
            tracking.Started = true;
            try
            {
                for (var i = 0; ; i++)
                {
                    await DelayObservingCancellation(tracking, delayMs, cancellationToken);
                    Interlocked.Increment(ref tracking.YieldCount);
                    yield return i;
                }
            }
            finally
            {
                tracking.FinallyRan = true;
            }
        }

        private static async Task DelayObservingCancellation(Tracking tracking, int delayMs, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(delayMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                tracking.CancellationObserved = true;
                throw;
            }
        }

        public Task<bool> WasFinallyRun(string trackingKey) => Task.FromResult(GetTracking(trackingKey).FinallyRan);

        public Task<bool> WasCancellationObserved(string trackingKey) => Task.FromResult(GetTracking(trackingKey).CancellationObserved);

        public Task<int> GetYieldCount(string trackingKey) => Task.FromResult(Volatile.Read(ref GetTracking(trackingKey).YieldCount));

        public Task DeactivateSelf()
        {
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        public Task<string> Ping() => Task.FromResult("pong");
    }
}
