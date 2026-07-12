using System.Collections.Generic;
using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Custom payload type carried over a stream, to prove item serialization is the same
    /// Orleans codec machinery as unary results.
    /// </summary>
    [GenerateSerializer]
    public sealed record StreamPayload([property: Id(0)] int Sequence, [property: Id(1)] string Label);

    /// <summary>
    /// Probe grain for the IAsyncEnumerable streaming tests (openspec
    /// rework-async-enumerable-streaming / ROADMAP 1.8). Streams dispatch through Orleans'
    /// pull-based enumeration over ordinary unary RPC calls; server-side effects (yield
    /// progress, cancellation observation, enumerator disposal) are recorded in static
    /// per-key state so tests can verify them from the client via the probe methods.
    /// </summary>
    public interface IStreamingTestGrain : IRpcGrainInterfaceWithStringKey
    {
        /// <summary>Yields 0..count-1, all synchronously available.</summary>
        IAsyncEnumerable<int> Counted(int count);

        /// <summary>
        /// Overload-resolution probe (arity 1): yields the single value <c>1000 + count</c>.
        /// The spec claims method identity (including overload resolution) travels in the
        /// serialized invokable; this and its two-arg sibling prove the right overload runs.
        /// </summary>
        IAsyncEnumerable<int> Overloaded(int count);

        /// <summary>Overload-resolution probe (arity 2): yields the single value <c>2000 + a + b</c>.</summary>
        IAsyncEnumerable<int> Overloaded(int a, int b);

        /// <summary>
        /// Yields 0..count-1 synchronously while recording each yield under
        /// <paramref name="trackingKey"/> — the backpressure probe: the recorded high-water
        /// mark shows exactly how far the producer advanced ahead of the consumer.
        /// </summary>
        IAsyncEnumerable<int> CountedTracked(string trackingKey, int count);

        /// <summary>Yields 0..count-1 with a non-cancellable delay before each item.</summary>
        IAsyncEnumerable<int> CountedWithDelay(int count, int delayMs);

        /// <summary>
        /// Waits on a test-controlled, non-cancellable gate before yielding one item. This
        /// models a producer which does not cooperate with enumeration-token cancellation.
        /// </summary>
        IAsyncEnumerable<int> NonCooperativeWait(string trackingKey);

        /// <summary>Streams custom payload objects.</summary>
        IAsyncEnumerable<StreamPayload> Payloads(int count);

        /// <summary>Completes without yielding.</summary>
        IAsyncEnumerable<string> Empty();

        /// <summary>
        /// Yields 0..count-1 (asynchronously, one item per poll) and then throws
        /// <see cref="System.InvalidOperationException"/>.
        /// </summary>
        IAsyncEnumerable<int> FailAfter(string trackingKey, int count);

        /// <summary>
        /// Yields forever with a cancellable delay between items, recording cancellation
        /// observation and finally-block execution under <paramref name="trackingKey"/>.
        /// </summary>
        IAsyncEnumerable<int> Endless(string trackingKey, int delayMs);

        /// <summary>
        /// Same shape as <see cref="Endless"/>; exists so an authorization filter can deny it
        /// by method name to prove stream starts are authorized against the streamed method.
        /// </summary>
        IAsyncEnumerable<int> SecuredNumbers(string trackingKey);

        /// <summary>True once the producer's finally block ran (enumerator disposed).</summary>
        Task<bool> WasFinallyRun(string trackingKey);

        /// <summary>True once the producer observed its cancellation token firing.</summary>
        Task<bool> WasCancellationObserved(string trackingKey);

        /// <summary>Number of items the tracked producer has yielded so far.</summary>
        Task<int> GetYieldCount(string trackingKey);

        /// <summary>Requests deactivation of this activation (DeactivateOnIdle).</summary>
        Task DeactivateSelf();

        Task<string> Ping();
    }
}
