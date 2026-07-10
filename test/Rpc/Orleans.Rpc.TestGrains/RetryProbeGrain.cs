using System.Threading;
using System.Threading.Tasks;
using Orleans;
using Orleans.Concurrency;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    /// <summary>
    /// Implementation of <see cref="IRetryProbeGrain"/>. The first physical call sleeps long
    /// enough that a short client-side request timeout elapses before it answers (so the
    /// client retries while the server is still processing it - the request was never lost,
    /// just slow); every later physical call answers quickly, well within its own attempt's
    /// timeout window. Each response is labelled with the physical call number, so a test can
    /// tell whether a retried call's caller received the retry's own response or a stale
    /// response from the earlier, merely-slow-not-lost attempt.
    ///
    /// [Reentrant] because the retry-correlation timing model needs the retry attempt to
    /// execute on the grain concurrently with the still-running first attempt. Before ROADMAP
    /// 1.5 (add-activation-semantics) that concurrency existed by accident - the server had no
    /// per-activation gate; now it is an explicit opt-out, exactly as the D5 note in
    /// RetryCorrelationTests prescribed.
    /// </summary>
    [Reentrant]
    public class RetryProbeGrain : Grain, IRetryProbeGrain
    {
        public const int FirstCallDelayMs = 600;
        public const int LaterCallDelayMs = 250;

        private int _callCount;

        public Task<string> SlowPing() => SlowPingCore();

        public Task<string> SlowUnreliablePing() => SlowPingCore();

        public Task<int> GetCallCount() => Task.FromResult(Volatile.Read(ref _callCount));

        private async Task<string> SlowPingCore()
        {
            var callNumber = Interlocked.Increment(ref _callCount);
            await Task.Delay(callNumber == 1 ? FirstCallDelayMs : LaterCallDelayMs);
            return $"call-{callNumber}";
        }
    }
}
