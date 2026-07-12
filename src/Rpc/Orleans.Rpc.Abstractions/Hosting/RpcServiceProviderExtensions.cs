using System;
using Microsoft.Extensions.DependencyInjection;
using Orleans;

namespace Granville.Rpc.Hosting
{
    /// <summary>
    /// Typed accessors for RPC-owned services. These methods keep the RPC service key as an
    /// implementation detail so consumers do not need to resolve services by string.
    /// </summary>
    public static class RpcServiceProviderExtensions
    {
        /// <summary>The service key used internally for RPC-owned Orleans services.</summary>
        public const string ServiceKey = "rpc";

        /// <summary>Gets an RPC-owned keyed service.</summary>
        public static T GetRequiredRpcService<T>(this IServiceProvider serviceProvider)
            where T : notnull
        {
            ArgumentNullException.ThrowIfNull(serviceProvider);
            return serviceProvider.GetRequiredKeyedService<T>(ServiceKey);
        }

        /// <summary>Gets the RPC grain factory without selecting an unkeyed Orleans factory.</summary>
        public static IGrainFactory GetRequiredRpcGrainFactory(this IServiceProvider serviceProvider)
            => serviceProvider.GetRequiredRpcService<IGrainFactory>();
    }
}
