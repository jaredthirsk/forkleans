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
            // implementation over the RPC-owned (keyed "rpc") GrainReferenceActivator + the
            // keyed ("rpc") resolvers.
            services.TryAddSingleton<RpcGrainFactory>(sp => new RpcGrainFactory(
                sp.GetRequiredKeyedService<GrainReferenceActivator>("rpc"),
                sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                sp.GetRequiredKeyedService<GrainInterfaceTypeToGrainTypeResolver>("rpc")));

            // Keyed registration for coexistence with an Orleans client in the same container;
            // unkeyed fallback for standalone RPC hosts.
            services.AddKeyedSingleton<IGrainFactory>("rpc", (sp, key) => sp.GetRequiredService<RpcGrainFactory>());
            services.TryAddFromExisting<IGrainFactory, RpcGrainFactory>();

            // Use keyed singleton for RPC to avoid conflicts with Orleans client
            services.TryAddKeyedSingleton<GrainInterfaceTypeToGrainTypeResolver>("rpc", (sp, key) => new GrainInterfaceTypeToGrainTypeResolver(
                sp.GetRequiredKeyedService<IClusterManifestProvider>("rpc")));

            // RPC reference binding is explicit, never name-based: the keyed ("rpc")
            // GrainReferenceActivator contains exactly the RPC activator provider, which binds
            // every grain/interface pair (proxy-backed when a generated proxy exists). In
            // Orleans-coexistence hosts the Orleans client keeps its own unkeyed activator and
            // providers — the keyed-DI boundary, not a type-name convention, decides which
            // system binds a reference. The RPC provider is deliberately NOT registered as an
            // unkeyed IGrainReferenceActivatorProvider so it can never capture references
            // inside an Orleans client's activator.
            services.TryAddSingleton<RpcGrainReferenceActivatorProvider>();
            services.AddKeyedSingleton<GrainReferenceActivator>("rpc", (sp, key) => new GrainReferenceActivator(
                sp,
                new IGrainReferenceActivatorProvider[] { sp.GetRequiredService<RpcGrainReferenceActivatorProvider>() }));
            // Standalone fallback so public Orleans components (e.g. OrleansJsonSerializer's
            // lazy resolution) can resolve an activator; an Orleans client's own registration
            // takes precedence when it is registered first.
            services.TryAddSingleton<GrainReferenceActivator>(sp => sp.GetRequiredKeyedService<GrainReferenceActivator>("rpc"));

            // Proxy type lookups: Granville-generated proxies (assembly scan) and the
            // code-generation manifest (public TypeManifestOptions.InterfaceProxies).
            services.TryAddSingleton<GranvilleRpcProvider>();
            services.TryAddSingleton<RpcProxyProvider>();

            // Interface version lookup from the RPC manifest (replaces Orleans' internal
            // GrainVersionManifest).
            services.TryAddSingleton<RpcInterfaceVersionProvider>(sp => new RpcInterfaceVersionProvider(
                sp.GetRequiredKeyedService<IClusterManifestProvider>("rpc")));

            // Register RPC runtime components. RPC code resolves the reference runtime by
            // concrete type (or keyed); the unkeyed IGrainReferenceRuntime is deliberately not
            // registered — in coexistence hosts it belongs to the Orleans client, and nothing
            // in RPC consumes it.
            services.TryAddSingleton<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>(sp => new Granville.Rpc.Runtime.RpcGrainReferenceRuntime(
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>>(),
                sp.GetRequiredKeyedService<GrainReferenceActivator>("rpc"),
                sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                sp.GetRequiredService<OutsideRpcClient>()));
            services.AddKeyedSingleton<IGrainReferenceRuntime>("rpc", (sp, key) =>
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

            // GrainCancellationToken is explicitly unsupported over RPC (use CancellationToken):
            // override Orleans' codec — whose activation needs the internal
            // IGrainCancellationTokenRuntime — with one that throws an actionable error.
            // FieldCodecs entries take precedence over Serializers-discovered codecs.
            services.Configure<TypeManifestOptions>(options =>
                options.FieldCodecs.Add(typeof(Granville.Rpc.Serialization.GrainCancellationTokenNotSupportedCodec)));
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
