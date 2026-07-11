#nullable enable
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Configuration.Internal;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;
using Granville.Rpc.Configuration;
using Granville.Rpc.Transport;
using Orleans.Serialization;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.Configuration;
using System;

namespace Granville.Rpc.Hosting
{
    /// <summary>
    /// Default services for the RPC client. Every registration here is either RPC-owned or a
    /// public Orleans API — no Orleans-internal type is registered (see the
    /// <c>orleans-integration</c> spec and the exit-orleans-fork change's disposition table for
    /// what the fork-era copies of Orleans' internal client defaults were replaced with).
    /// </summary>
    internal static class DefaultRpcClientServices
    {
        private static readonly ServiceDescriptor ServiceDescriptor = new(typeof(ServicesAdded), new ServicesAdded());

        internal static void AddDefaultServices(IRpcClientBuilder builder)
        {
            var services = builder.Services;
            if (services.Contains(ServiceDescriptor))
            {
                return;
            }

            services.Add(ServiceDescriptor);

            // Common services
            services.AddLogging();
            services.AddOptions();
            services.TryAddSingleton<TimeProvider>(TimeProvider.System);

            // RPC Client - following Orleans pattern of separation
            services.TryAddSingleton<OutsideRpcClient>();
            services.TryAddSingleton<RpcClusterClient>();
            services.TryAddFromExisting<IRpcClient, RpcClusterClient>();
            services.TryAddFromExisting<IClusterClient, RpcClusterClient>();
            services.AddFromExisting<IHostedService, RpcClusterClient>();

            // RPC client lifecycle
            services.TryAddSingleton<RpcClientLifecycleSubject>();
            services.TryAddFromExisting<IClusterClientLifecycle, RpcClientLifecycleSubject>();

            // Local client details
            services.TryAddSingleton<ILocalClientDetails, LocalRpcClientDetails>();

            // Zone detection strategy (default is null, can be overridden by user)
            services.TryAddSingleton<Zones.IZoneDetectionStrategy>(sp => null!);

            // Grain factory and references: RpcGrainFactory is a public-API IGrainFactory
            // implementation over GrainReferenceActivator + the keyed ("rpc") resolvers.
            services.TryAddSingleton<RpcGrainFactory>(sp => new RpcGrainFactory(
                sp.GetRequiredService<GrainReferenceActivator>(),
                sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                sp.GetRequiredKeyedService<GrainInterfaceTypeToGrainTypeResolver>("rpc")));

            // Keyed registration for coexistence with an Orleans client in the same container;
            // unkeyed fallback for standalone RPC hosts.
            services.AddKeyedSingleton<IGrainFactory>("rpc", (sp, key) => sp.GetRequiredService<RpcGrainFactory>());
            services.TryAddFromExisting<IGrainFactory, RpcGrainFactory>();

            // Use keyed singleton for RPC to avoid conflicts with Orleans client
            services.TryAddKeyedSingleton<GrainInterfaceTypeToGrainTypeResolver>("rpc", (sp, key) => new GrainInterfaceTypeToGrainTypeResolver(
                sp.GetRequiredKeyedService<IClusterManifestProvider>("rpc")));
            services.TryAddSingleton<GrainReferenceActivator>();

            // The RPC reference activator provider handles RPC interfaces ("Rpc" in the name)
            // and untyped references; in Orleans-coexistence hosts the Orleans client's own
            // providers handle everything else.
            services.AddSingleton<IGrainReferenceActivatorProvider, RpcGrainReferenceActivatorProvider>();

            // Proxy type lookups: Granville-generated proxies (assembly scan) and the
            // code-generation manifest (public TypeManifestOptions.InterfaceProxies).
            services.TryAddSingleton<GranvilleRpcProvider>();
            services.TryAddSingleton<RpcProxyProvider>();

            // Interface version lookup from the RPC manifest (replaces Orleans' internal
            // GrainVersionManifest).
            services.TryAddSingleton<RpcInterfaceVersionProvider>(sp => new RpcInterfaceVersionProvider(
                sp.GetRequiredKeyedService<IClusterManifestProvider>("rpc")));

            // Register RPC runtime components
            services.TryAddSingleton<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>();

            // Register the RPC grain reference runtime as the primary IGrainReferenceRuntime
            services.TryAddSingleton<IGrainReferenceRuntime>(sp =>
                sp.GetRequiredService<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>());

            // Register GrainPropertiesResolver as keyed service for RPC
            services.AddKeyedSingleton<GrainPropertiesResolver>("rpc", (sp, key) =>
                new GrainPropertiesResolver(
                    sp.GetRequiredKeyedService<IClusterManifestProvider>("rpc")
                ));
            // For standalone mode, also register as unkeyed
            services.TryAddSingleton<GrainPropertiesResolver>(sp =>
                sp.GetRequiredKeyedService<GrainPropertiesResolver>("rpc"));

            // Type metadata
            services.AddSingleton<GrainInterfaceTypeResolver>();
            services.AddSingleton<IGrainInterfaceTypeProvider, AttributeGrainInterfaceTypeProvider>();

            // GrainTypeOptions.Interfaces feeds handshake contract validation
            // (OutsideRpcClient.GetLocalGrainInterfacesById); populated from the public
            // code-generation manifest, replacing Orleans' internal DefaultGrainTypeOptionsProvider.
            services.TryAddSingleton<IConfigureOptions<GrainTypeOptions>, RpcClientGrainTypeOptionsProvider>();

            // Cluster manifest provider for RPC with multi-server support
            // Use keyed service to avoid overriding Orleans client's manifest provider
            services.AddKeyedSingleton<MultiServerManifestProvider>("rpc");
            services.AddKeyedSingleton<IClusterManifestProvider>("rpc", (sp, key) => sp.GetRequiredKeyedService<MultiServerManifestProvider>("rpc"));

            // For standalone RPC client (without Orleans), register as unkeyed to support GrainPropertiesResolver
            // TryAddSingleton ensures Orleans client's manifest provider takes precedence when both are present
            services.TryAddSingleton<IClusterManifestProvider>(sp => sp.GetRequiredKeyedService<MultiServerManifestProvider>("rpc"));

            // Serialization
            services.AddSerializer(serializer =>
            {
                // Add the RPC abstractions assembly for protocol messages
                serializer.AddAssembly(typeof(Protocol.RpcMessage).Assembly);

                // Force load the metadata provider
                var metadataProviderType = typeof(Protocol.RpcMessage).Assembly.GetType("OrleansCodeGen.GranvilleRpcAbstractions.Metadata_GranvilleRpcAbstractions");
                if (metadataProviderType != null)
                {
                    serializer.Services.AddSingleton(typeof(IConfigureOptions<TypeManifestOptions>), metadataProviderType);
                }

                // Register VoidTaskResult codec as a safety net
                serializer.Services.AddSingleton<IFieldCodec<object>, Granville.Rpc.Serialization.VoidTaskResultCodec>();
            });
            services.AddSingleton<ITypeNameFilter, AllowGranvilleTypes>();
            services.AddSingleton<OnDeserializedCallbacks>();
            services.AddSingleton<IPostConfigureOptions<OrleansJsonSerializerOptions>, ConfigureOrleansJsonSerializerOptions>();
            services.AddSingleton<OrleansJsonSerializer>();

            // RPC Session Factory for isolated serialization
            services.TryAddSingleton<RpcSerializationSessionFactory>();

            // RPC Transport
            //services.TryAddSingleton<IRpcTransportFactory, DefaultRpcTransportFactory>();  // We don't have a default factory, so the user needs to add this in their application.

            // RPC Protocol
            services.TryAddSingleton<Rpc.Protocol.RpcMessageSerializer>();

            // Options validation - executed by RpcClusterClient's constructor via the
            // IConfigurationValidator pipeline, so misconfiguration fails at startup.
            services.AddSingleton<IConfigurationValidator, RpcClientOptionsValidator>();
        }

        private class AllowGranvilleTypes : ITypeNameFilter
        {
            public bool? IsTypeNameAllowed(string typeName, string assemblyName)
            {
                if (assemblyName is { Length: > 0 } && assemblyName.Contains("Granville"))
                {
                    return true;
                }

                return null;
            }
        }

        private class ServicesAdded { }
    }
}
