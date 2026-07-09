using System.Threading;
using System.Threading.Tasks;
using Orleans;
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
    /// </summary>
    public class RetryProbeGrain : Grain, IRetryProbeGrain
    {
        public const int FirstCallDelayMs = 600;
        public const int LaterCallDelayMs = 250;

        private int _callCount;

        public async Task<string> SlowPing()
        {
            var callNumber = Interlocked.Increment(ref _callCount);
            await Task.Delay(callNumber == 1 ? FirstCallDelayMs : LaterCallDelayMs);
            return $"call-{callNumber}";
        }
    }
}
