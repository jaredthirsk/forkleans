using System;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Serialization.Configuration;

namespace Granville.Rpc.Configuration
{
    /// <summary>
    /// Populates <see cref="GrainTypeOptions"/> from the code-generation manifest
    /// (<see cref="TypeManifestOptions"/>), replacing Orleans' internal
    /// <c>DefaultGrainTypeOptionsProvider</c> with the same selection rules. The RPC client
    /// reads <see cref="GrainTypeOptions.Interfaces"/> to enumerate its local grain interfaces
    /// for handshake contract validation (<c>OutsideRpcClient.GetLocalGrainInterfacesById</c>).
    /// </summary>
    internal sealed class RpcClientGrainTypeOptionsProvider : IConfigureOptions<GrainTypeOptions>
    {
        private readonly TypeManifestOptions _typeManifestOptions;

        public RpcClientGrainTypeOptionsProvider(IOptions<TypeManifestOptions> typeManifestOptions)
            => _typeManifestOptions = typeManifestOptions.Value;

        public void Configure(GrainTypeOptions options)
        {
            foreach (var type in _typeManifestOptions.Interfaces)
            {
                if (typeof(IAddressable).IsAssignableFrom(type))
                {
                    options.Interfaces.Add(type);
                }
            }

            foreach (var type in _typeManifestOptions.InterfaceImplementations)
            {
                if (type.IsAbstract || type.IsInterface || !typeof(IGrain).IsAssignableFrom(type))
                {
                    continue;
                }

                options.Classes.Add(type switch
                {
                    { IsGenericType: true, IsConstructedGenericType: false } => type.GetGenericTypeDefinition(),
                    _ => type
                });
            }
        }
    }
}
