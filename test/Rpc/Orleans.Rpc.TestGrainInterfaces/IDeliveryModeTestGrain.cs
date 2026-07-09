using System.Threading.Tasks;
using Granville.Rpc;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Grain interface exercising per-method delivery mode routing: one method attributed
    /// unreliable, one attributed reliable-ordered, and one left unattributed (must default
    /// to reliable-ordered).
    /// </summary>
    public interface IDeliveryModeTestGrain : IRpcGrainInterfaceWithStringKey
    {
        [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
        Task<string> UnreliablePing();

        [RpcMethod(DeliveryMode = RpcDeliveryMode.ReliableOrdered)]
        Task<string> ReliableOrderedPing();

        Task<string> UnattributedPing();

        // Decorated with RpcMethodAttribute for an unrelated property, DeliveryMode left at
        // its default. Probes whether this behaves like UnattributedPing (both "no explicit
        // choice made") or silently differs because RpcMethodAttribute.DeliveryMode's own
        // property initializer (RpcDeliveryMode.Reliable) disagrees with
        // RpcDeliveryModeResolver's no-attribute fallback (RpcDeliveryMode.ReliableOrdered).
        [RpcMethod(MaxMessageSize = 32768)]
        Task<string> PartiallyAttributedPing();
    }
}
