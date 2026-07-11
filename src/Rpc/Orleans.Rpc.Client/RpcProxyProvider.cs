using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Options;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization.Configuration;
using Orleans.Serialization.TypeSystem;

namespace Granville.Rpc
{
    /// <summary>
    /// Maps a <see cref="GrainInterfaceType"/> to the corresponding code-generated proxy type.
    /// Built from the public <see cref="TypeManifestOptions.InterfaceProxies"/> manifest — the
    /// same source Orleans' internal <c>RpcProvider</c> uses — so it works against stock
    /// Microsoft.Orleans packages without any internal access.
    /// </summary>
    internal sealed class RpcProxyProvider
    {
        private readonly TypeConverter _typeConverter;
        private readonly Dictionary<GrainInterfaceType, Type> _mapping;

        public RpcProxyProvider(
            IOptions<TypeManifestOptions> config,
            GrainInterfaceTypeResolver resolver,
            TypeConverter typeConverter)
        {
            _typeConverter = typeConverter ?? throw new ArgumentNullException(nameof(typeConverter));
            _mapping = new Dictionary<GrainInterfaceType, Type>();
            foreach (var proxyType in config.Value.InterfaceProxies)
            {
                if (!typeof(IAddressable).IsAssignableFrom(proxyType))
                {
                    continue;
                }

                var type = proxyType switch
                {
                    { IsGenericType: true } => proxyType.GetGenericTypeDefinition(),
                    _ => proxyType
                };

                var grainInterface = GetMainInterface(type);
                if (grainInterface is null)
                {
                    continue;
                }

                var id = resolver.GetGrainInterfaceType(grainInterface);
                _mapping[id] = type;
            }

            // The most-derived interface the proxy implements is the grain interface it proxies.
            static Type GetMainInterface(Type t)
            {
                Type result = null;
                foreach (var candidate in t.GetInterfaces())
                {
                    if (result is null || result.IsAssignableFrom(candidate))
                    {
                        result = candidate;
                    }
                }

                return result switch
                {
                    { IsGenericType: true } => result.GetGenericTypeDefinition(),
                    _ => result
                };
            }
        }

        /// <summary>
        /// Try to get the proxy type for a given interface.
        /// </summary>
        /// <param name="interfaceType">The grain interface type.</param>
        /// <param name="proxyType">The proxy type if found.</param>
        /// <returns>True if a proxy type was found, false otherwise.</returns>
        public bool TryGet(GrainInterfaceType interfaceType, [NotNullWhen(true)] out Type proxyType)
        {
            GrainInterfaceType lookupId;
            Type[] args;
            if (GenericGrainInterfaceType.TryParse(interfaceType, out var genericId))
            {
                lookupId = genericId.GetGenericGrainType().Value;
                args = genericId.GetArguments(_typeConverter);
            }
            else
            {
                lookupId = interfaceType;
                args = null;
            }

            if (!_mapping.TryGetValue(lookupId, out proxyType))
            {
                return false;
            }

            if (args is not null)
            {
                proxyType = proxyType.MakeGenericType(args);
            }

            return true;
        }
    }
}
