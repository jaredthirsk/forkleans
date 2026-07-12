using System;

namespace Granville.Rpc.Hosting
{
    /// <summary>Standalone-mode configuration for RPC servers.</summary>
    public static class RpcServerStandaloneExtensions
    {
        /// <summary>
        /// Explicitly installs unkeyed compatibility aliases for an RPC-only container.
        /// </summary>
        public static IRpcServerBuilder UseOrleansRpcStandalone(this IRpcServerBuilder builder)
        {
            ArgumentNullException.ThrowIfNull(builder);
            DefaultRpcServerServices.AddStandaloneServices(builder);
            return builder;
        }
    }
}
