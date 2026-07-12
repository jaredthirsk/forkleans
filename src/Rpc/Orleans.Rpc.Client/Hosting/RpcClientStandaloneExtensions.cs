using System;

namespace Granville.Rpc.Hosting
{
    /// <summary>Standalone-mode configuration for RPC clients.</summary>
    public static class RpcClientStandaloneExtensions
    {
        /// <summary>
        /// Explicitly installs unkeyed compatibility aliases for an RPC-only container.
        /// </summary>
        public static IRpcClientBuilder UseOrleansRpcClientStandalone(this IRpcClientBuilder builder)
        {
            ArgumentNullException.ThrowIfNull(builder);
            DefaultRpcClientServices.AddStandaloneServices(builder);
            return builder;
        }
    }
}
