using System.Threading.Tasks;
using Granville.Rpc;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Grain interface used to probe <c>RpcClientOptions.MaxRetryAttempts</c>/<c>RetryDelayMs</c>
    /// retry-on-timeout behavior: the first physical call is slow enough to make the caller's
    /// first attempt time out, and each call's response identifies which physical invocation
    /// produced it.
    /// </summary>
    public interface IRetryProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<string> SlowPing();

        /// <summary>
        /// Same timing as <see cref="SlowPing"/> but attributed Unreliable: the client must
        /// never retry it, even with retries opted in, because replaying an unreliable message
        /// contradicts the delivery mode's contract.
        /// </summary>
        [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
        Task<string> SlowUnreliablePing();

        /// <summary>
        /// Returns how many physical invocations this activation has received across both
        /// slow-ping methods, so tests can assert on retry (or no-retry) dispatch counts.
        /// </summary>
        Task<int> GetCallCount();
    }
}
