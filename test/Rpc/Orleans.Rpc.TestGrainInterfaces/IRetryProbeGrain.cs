using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Grain interface used to probe <c>RpcClientOptions.MaxRetryAttempts</c>/<c>RetryDelayMs</c>
    /// retry-on-timeout behavior: every physical call is slow enough to make the caller's
    /// first attempt time out, and each call's response identifies which physical invocation
    /// produced it.
    /// </summary>
    public interface IRetryProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<string> SlowPing();
    }
}
