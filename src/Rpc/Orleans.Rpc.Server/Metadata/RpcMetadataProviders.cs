using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization.Configuration;
using Orleans.Serialization.TypeSystem;

namespace Granville.Rpc.Metadata
{
    /// <summary>
    /// Populates <see cref="GrainTypeOptions"/> from the code-generation manifest
    /// (<see cref="TypeManifestOptions"/>), replacing Orleans' internal
    /// <c>DefaultGrainTypeOptionsProvider</c> with the same selection rules.
    /// </summary>
    internal sealed class RpcGrainTypeOptionsProvider : IConfigureOptions<GrainTypeOptions>
    {
        private readonly TypeManifestOptions _typeManifestOptions;

        public RpcGrainTypeOptionsProvider(IOptions<TypeManifestOptions> typeManifestOptions)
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

    /// <summary>
    /// Adds type-name and diagnostic properties to grain and grain-interface manifest entries,
    /// replacing Orleans' internal <c>TypeNameGrainPropertiesProvider</c>.
    /// </summary>
    internal sealed class RpcTypeNameGrainPropertiesProvider : IGrainPropertiesProvider, IGrainInterfacePropertiesProvider
    {
        public void Populate(Type grainClass, GrainType grainType, Dictionary<string, string> properties)
        {
            properties[WellKnownGrainTypeProperties.TypeName] = grainClass.Name;
            properties[WellKnownGrainTypeProperties.FullTypeName] = grainClass.FullName;
            properties["diag.type"] = RuntimeTypeNameFormatter.Format(grainClass);
            properties["diag.asm"] = grainClass.Assembly.GetName().Name;
        }

        public void Populate(Type interfaceType, GrainInterfaceType interfaceId, Dictionary<string, string> properties)
        {
            properties[WellKnownGrainInterfaceProperties.TypeName] = interfaceType.Name;
            properties["diag.type"] = RuntimeTypeNameFormatter.Format(interfaceType);
            properties["diag.asm"] = interfaceType.Assembly.GetName().Name;
        }
    }

    /// <summary>
    /// Adds the <c>interface.N</c> implemented-interface properties to grain manifest entries
    /// (load-bearing for interface-to-grain mapping), replacing Orleans' internal
    /// <c>ImplementedInterfaceProvider</c>.
    /// </summary>
    internal sealed class RpcImplementedInterfaceProvider : IGrainPropertiesProvider
    {
        private readonly GrainInterfaceTypeResolver _interfaceTypeResolver;

        public RpcImplementedInterfaceProvider(GrainInterfaceTypeResolver interfaceTypeResolver)
            => _interfaceTypeResolver = interfaceTypeResolver;

        public void Populate(Type grainClass, GrainType grainType, Dictionary<string, string> properties)
        {
            var counter = 0;
            foreach (var @interface in grainClass.GetInterfaces())
            {
                if (!IsGrainInterface(@interface)) continue;

                var type = @interface switch
                {
                    { IsGenericType: true } when grainClass is { IsGenericType: true } => @interface.GetGenericTypeDefinition(),
                    _ => @interface
                };
                var interfaceId = _interfaceTypeResolver.GetGrainInterfaceType(type);
                properties[$"{WellKnownGrainTypeProperties.ImplementedInterfacePrefix}{counter}"] = interfaceId.ToString();
                ++counter;
            }
        }

        internal static bool IsGrainInterface(Type type)
        {
            if (type.IsClass)
                return false;
            if (type == typeof(IGrainObserver) || type == typeof(IAddressable) || type == typeof(IGrainExtension))
                return false;
            if (type == typeof(IGrain) || type == typeof(IGrainWithGuidKey) || type == typeof(IGrainWithIntegerKey)
                || type == typeof(IGrainWithGuidCompoundKey) || type == typeof(IGrainWithIntegerCompoundKey))
                return false;
            if (type == typeof(ISystemTarget))
                return false;

            return typeof(IAddressable).IsAssignableFrom(type);
        }
    }

    /// <summary>
    /// Applies attribute-declared interface properties (e.g. <c>[Version]</c>) via the public
    /// <see cref="IGrainInterfacePropertiesProviderAttribute"/> contract, replacing Orleans'
    /// internal <c>AttributeGrainInterfacePropertiesProvider</c>.
    /// </summary>
    internal sealed class RpcAttributeGrainInterfacePropertiesProvider : IGrainInterfacePropertiesProvider
    {
        private readonly IServiceProvider _serviceProvider;

        public RpcAttributeGrainInterfacePropertiesProvider(IServiceProvider serviceProvider)
            => _serviceProvider = serviceProvider;

        public void Populate(Type interfaceType, GrainInterfaceType grainInterfaceType, Dictionary<string, string> properties)
        {
            foreach (var attr in interfaceType.GetCustomAttributes(inherit: true))
            {
                if (attr is IGrainInterfacePropertiesProviderAttribute providerAttribute)
                {
                    providerAttribute.Populate(_serviceProvider, interfaceType, properties);
                }
            }
        }
    }
}
