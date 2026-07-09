using System;
using Granville.Rpc;
using LiteNetLib;

namespace Granville.Rpc.Transport.LiteNetLib
{
    /// <summary>
    /// Maps the transport-agnostic <see cref="RpcDeliveryMode"/> to LiteNetLib's
    /// <see cref="DeliveryMethod"/> for per-send channel selection.
    /// </summary>
    internal static class LiteNetLibDeliveryMethodMapper
    {
        public static DeliveryMethod ToDeliveryMethod(RpcDeliveryMode deliveryMode) => deliveryMode switch
        {
            RpcDeliveryMode.Unreliable => DeliveryMethod.Unreliable,
            RpcDeliveryMode.Reliable => DeliveryMethod.ReliableUnordered,
            RpcDeliveryMode.ReliableOrdered => DeliveryMethod.ReliableOrdered,
            _ => throw new ArgumentOutOfRangeException(nameof(deliveryMode), deliveryMode, null)
        };
    }
}
