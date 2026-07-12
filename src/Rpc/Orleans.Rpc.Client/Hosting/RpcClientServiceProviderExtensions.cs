using System;
using Microsoft.Extensions.DependencyInjection;

namespace Granville.Rpc
{
    /// <summary>Typed accessors for RPC-client services.</summary>
    public static class RpcClientServiceProviderExtensions
    {
        /// <summary>Gets the RPC client without resolving the shared <c>IClusterClient</c> service.</summary>
        public static IRpcClient GetRequiredRpcClient(this IServiceProvider serviceProvider)
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);
            return serviceProvider.GetRequiredService<IRpcClient>();
        }
    }
}
