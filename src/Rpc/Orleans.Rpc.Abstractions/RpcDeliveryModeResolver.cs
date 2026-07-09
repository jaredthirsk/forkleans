using System.Reflection;

namespace Granville.Rpc
{
    /// <summary>
    /// Resolves the wire delivery mode for an RPC method call from the target method's
    /// <see cref="RpcMethodAttribute"/>. Used independently by the client (when sending a
    /// request) and the server (when sending the response), so both sides derive the same
    /// delivery mode from the same source of truth without needing a wire-carried field.
    /// </summary>
    public static class RpcDeliveryModeResolver
    {
        /// <summary>
        /// Resolves the delivery mode for the given method. Methods not decorated with
        /// <see cref="RpcMethodAttribute"/> (or whose method metadata could not be resolved)
        /// default to <see cref="RpcDeliveryMode.ReliableOrdered"/>.
        /// </summary>
        public static RpcDeliveryMode Resolve(MethodInfo? method)
        {
            var attribute = method?.GetCustomAttribute<RpcMethodAttribute>(inherit: true);
            return attribute?.DeliveryMode ?? RpcDeliveryMode.ReliableOrdered;
        }
    }
}
