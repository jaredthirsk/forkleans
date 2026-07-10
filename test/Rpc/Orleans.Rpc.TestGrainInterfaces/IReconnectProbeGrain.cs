using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Grain interface used by the reconnection tests (openspec add-client-reconnection):
    /// <see cref="Echo"/> proves a connection is usable, and <see cref="DelayedEcho"/> holds a
    /// request in flight long enough for a test to kill the server underneath it.
    /// </summary>
    public interface IReconnectProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<string> Echo(string message);

        /// <summary>
        /// Waits <paramref name="delayMs"/> before echoing, keeping the request in flight.
        /// </summary>
        Task<string> DelayedEcho(string message, int delayMs);
    }
}
