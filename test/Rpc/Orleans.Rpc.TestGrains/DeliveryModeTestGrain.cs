using System.Threading.Tasks;
using Orleans;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    /// <summary>
    /// Implementation of <see cref="IDeliveryModeTestGrain"/>.
    /// </summary>
    public class DeliveryModeTestGrain : Grain, IDeliveryModeTestGrain
    {
        public Task<string> UnreliablePing() => Task.FromResult("unreliable-pong");

        public Task<string> ReliableOrderedPing() => Task.FromResult("reliable-ordered-pong");

        public Task<string> UnattributedPing() => Task.FromResult("unattributed-pong");

        public Task<string> PartiallyAttributedPing() => Task.FromResult("partially-attributed-pong");
    }
}
