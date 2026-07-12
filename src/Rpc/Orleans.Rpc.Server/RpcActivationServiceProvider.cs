using System;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;
using Granville.Rpc.Hosting;

namespace Granville.Rpc
{
    /// <summary>
    /// Provides RPC-owned runtime services to an RPC grain activation without replacing the
    /// unkeyed Orleans services used by a co-hosted Orleans activation.
    /// </summary>
    internal sealed class RpcActivationServiceProvider : IServiceProvider
    {
        private readonly IServiceProvider _services;

        public RpcActivationServiceProvider(IServiceProvider services)
            => _services = services ?? throw new ArgumentNullException(nameof(services));

        public object? GetService(Type serviceType)
        {
            ArgumentNullException.ThrowIfNull(serviceType);

            if (serviceType == typeof(IGrainRuntime))
            {
                return _services.GetRequiredRpcService<IGrainRuntime>();
            }

            if (serviceType == typeof(IGrainFactory))
            {
                return _services.GetRequiredRpcGrainFactory();
            }

            return _services.GetService(serviceType);
        }
    }
}
