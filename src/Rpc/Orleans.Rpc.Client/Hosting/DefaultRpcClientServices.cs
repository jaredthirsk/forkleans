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
using Orleans.Serialization.Serializers;
using System;
using System.Linq;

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
            RpcStandaloneRegistrationState.GetOrAdd(services);

            // Common services
            services.AddLogging();
            services.AddOptions();
            services.TryAddSingleton<TimeProvider>(TimeProvider.System);

            // RPC Client - following Orleans pattern of separation
            services.TryAddSingleton<OutsideRpcClient>();
            services.TryAddSingleton<RpcClusterClient>(sp => new RpcClusterClient(
                sp,
                sp.GetRequiredService<OutsideRpcClient>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
                sp.GetRequiredKeyedService<IClusterClientLifecycle>(RpcServiceProviderExtensions.ServiceKey)));
            services.TryAddFromExisting<IRpcClient, RpcClusterClient>();
            services.AddFromExisting<IHostedService, RpcClusterClient>();

            // RPC client lifecycle
            services.TryAddSingleton<RpcClientLifecycleSubject>();
            services.TryAddKeyedSingleton<IClusterClientLifecycle>(RpcServiceProviderExtensions.ServiceKey, (sp, key) =>
                sp.GetRequiredService<RpcClientLifecycleSubject>());

            // Zone detection strategy (default is null, can be overridden by user)
            services.TryAddSingleton<Zones.IZoneDetectionStrategy>(sp => null!);

            // Grain factory and references: RpcGrainFactory is a public-API IGrainFactory
            // implementation over the RPC-owned (keyed "rpc") GrainReferenceActivator + the
            // keyed ("rpc") resolvers.
            services.TryAddSingleton<RpcObserverDirectory>(sp => new RpcObserverDirectory(
                sp.GetRequiredKeyedService<GrainReferenceActivator>(RpcServiceProviderExtensions.ServiceKey),
                sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                sp.GetRequiredService<IOptions<RpcClientOptions>>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RpcObserverDirectory>>()));
            services.TryAddSingleton<RpcGrainFactory>(sp =>
            {
                var observerDirectory = sp.GetRequiredService<RpcObserverDirectory>();
                var runtimeClient = sp.GetRequiredService<OutsideRpcClient>();
                runtimeClient.AttachObserverDirectory(observerDirectory);
                return new RpcGrainFactory(
                    sp.GetRequiredKeyedService<GrainReferenceActivator>("rpc"),
                    sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                    sp.GetRequiredKeyedService<GrainInterfaceTypeToGrainTypeResolver>("rpc"),
                    observerDirectory,
                    runtimeClient);
            });

            // RPC-owned Orleans services are keyed by default. The explicit standalone API adds
            // compatibility aliases only when an application intentionally has no Orleans host.
            services.AddKeyedSingleton<IGrainFactory>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => sp.GetRequiredService<RpcGrainFactory>());

            // Use keyed singleton for RPC to avoid conflicts with Orleans client
            services.TryAddKeyedSingleton<GrainInterfaceTypeToGrainTypeResolver>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => new GrainInterfaceTypeToGrainTypeResolver(
                sp.GetRequiredKeyedService<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey)));

            // RPC reference binding is explicit, never name-based: the keyed ("rpc")
            // GrainReferenceActivator contains exactly the RPC activator provider, which binds
            // every grain/interface pair (proxy-backed when a generated proxy exists). In
            // Orleans-coexistence hosts the Orleans client keeps its own unkeyed activator and
            // providers — the keyed-DI boundary, not a type-name convention, decides which
            // system binds a reference. The RPC provider is deliberately NOT registered as an
            // unkeyed IGrainReferenceActivatorProvider so it can never capture references
            // inside an Orleans client's activator.
            services.TryAddSingleton<RpcGrainReferenceActivatorProvider>();
            services.AddKeyedSingleton<GrainReferenceActivator>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => new GrainReferenceActivator(
                sp,
                new IGrainReferenceActivatorProvider[] { sp.GetRequiredService<RpcGrainReferenceActivatorProvider>() }));

            // Proxy type lookups: Granville-generated proxies (assembly scan) and the
            // code-generation manifest (public TypeManifestOptions.InterfaceProxies).
            services.TryAddSingleton<GranvilleRpcProvider>();
            services.TryAddSingleton<RpcProxyProvider>();

            // Interface version lookup from the RPC manifest (replaces Orleans' internal
            // GrainVersionManifest).
            services.TryAddSingleton<RpcInterfaceVersionProvider>(sp => new RpcInterfaceVersionProvider(
                sp.GetRequiredKeyedService<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey)));

            // Register RPC runtime components. RPC code resolves the reference runtime by
            // concrete type (or keyed); the unkeyed IGrainReferenceRuntime is deliberately not
            // registered — in coexistence hosts it belongs to the Orleans client, and nothing
            // in RPC consumes it.
            services.TryAddSingleton<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>(sp => new Granville.Rpc.Runtime.RpcGrainReferenceRuntime(
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>>(),
                sp.GetRequiredKeyedService<GrainReferenceActivator>(RpcServiceProviderExtensions.ServiceKey),
                sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                sp.GetRequiredService<OutsideRpcClient>()));
            services.AddKeyedSingleton<IGrainReferenceRuntime>(RpcServiceProviderExtensions.ServiceKey, (sp, key) =>
                sp.GetRequiredService<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>());

            // Register GrainPropertiesResolver as keyed service for RPC
            services.AddKeyedSingleton<GrainPropertiesResolver>(RpcServiceProviderExtensions.ServiceKey, (sp, key) =>
                new GrainPropertiesResolver(
                    sp.GetRequiredKeyedService<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey)
                ));

            // Type metadata
            services.AddSingleton<GrainInterfaceTypeResolver>();
            services.AddSingleton<IGrainInterfaceTypeProvider, AttributeGrainInterfaceTypeProvider>();

            // GrainTypeOptions.Interfaces feeds handshake contract validation
            // (OutsideRpcClient.GetLocalGrainInterfacesById); populated from the public
            // code-generation manifest, replacing Orleans' internal DefaultGrainTypeOptionsProvider.
            services.TryAddSingleton<IConfigureOptions<GrainTypeOptions>, RpcClientGrainTypeOptionsProvider>();

            // Cluster manifest provider for RPC with multi-server support
            // Use keyed service to avoid overriding Orleans client's manifest provider
            services.AddKeyedSingleton<MultiServerManifestProvider>(RpcServiceProviderExtensions.ServiceKey);
            services.AddKeyedSingleton<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => sp.GetRequiredKeyedService<MultiServerManifestProvider>(RpcServiceProviderExtensions.ServiceKey));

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

            });

            // This provider must precede Orleans' broad IAddressable provider regardless of
            // whether RPC or Orleans was registered first. The specialized codec itself is
            // context-aware: isolated RPC payloads bind through keyed "rpc" services, while
            // normal Orleans serialization binds through the unkeyed Orleans grain factory.
            if (!services.Any(descriptor => descriptor.ServiceType == typeof(ISpecializableCodec)
                && descriptor.ImplementationType == typeof(Granville.Rpc.Serialization.RpcObserverReferenceCodecProvider)))
            {
                services.Insert(0, ServiceDescriptor.Singleton<ISpecializableCodec, Granville.Rpc.Serialization.RpcObserverReferenceCodecProvider>());
            }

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
            services.AddSingleton<IConfigurationValidator, RpcClientServiceRegistrationValidator>();
        }

        internal static void AddStandaloneServices(IRpcClientBuilder builder)
        {
            var services = builder.Services;
            var state = RpcStandaloneRegistrationState.GetOrAdd(services);
            if (state.IsStandalone)
            {
                return;
            }

            var start = services.Count;

            services.AddSingleton<IClusterClient>(sp => sp.GetRequiredService<RpcClusterClient>());
            services.AddSingleton<IClusterClientLifecycle>(sp => sp.GetRequiredService<RpcClientLifecycleSubject>());
            services.AddSingleton<ILocalClientDetails, LocalRpcClientDetails>();
            services.AddSingleton<IGrainFactory>(sp => sp.GetRequiredRpcGrainFactory());
            services.AddSingleton<GrainReferenceActivator>(sp => sp.GetRequiredRpcService<GrainReferenceActivator>());
            services.AddSingleton<GrainPropertiesResolver>(sp => sp.GetRequiredRpcService<GrainPropertiesResolver>());
            services.AddSingleton<IClusterManifestProvider>(sp => sp.GetRequiredRpcService<IClusterManifestProvider>());

            state.Enable(services.Skip(start));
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
