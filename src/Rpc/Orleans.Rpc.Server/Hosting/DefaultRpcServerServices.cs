#nullable enable
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Orleans.Configuration.Internal;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;
using Granville.Rpc.Configuration;
using Granville.Rpc.Metadata;
using Granville.Rpc.Runtime;
using Granville.Rpc.Transport;
using Orleans.Serialization;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.Configuration;
using Orleans.Serialization.TypeSystem;
using Orleans.Serialization.Serializers;
using System;
using System.Net;
using System.Linq;

namespace Granville.Rpc.Hosting
{
    /// <summary>
    /// Default services for the RPC server. Every registration here is either RPC-owned or a
    /// public Orleans API — no Orleans-internal type is registered (see the
    /// <c>orleans-integration</c> spec and the exit-orleans-fork change's disposition table for
    /// what the fork-era copies of Orleans' internal silo defaults were replaced with).
    /// </summary>
    internal static class DefaultRpcServerServices
    {
        private static readonly ServiceDescriptor ServiceDescriptor = new(typeof(ServicesAdded), new ServicesAdded());

        internal static void AddDefaultServices(IRpcServerBuilder builder)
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

            // Core RPC server components
            services.AddHostedService<RpcServerHostedService>();

            // RPC-specific lifecycle
            services.TryAddSingleton<RpcServerLifecycleSubject>();
            services.TryAddFromExisting<IRpcServerLifecycleSubject, RpcServerLifecycleSubject>();
            services.TryAddFromExisting<IRpcServerLifecycle, RpcServerLifecycleSubject>();
            services.TryAddFromExisting<ILifecycleSubject, RpcServerLifecycleSubject>();

            // Minimal local server details
            services.PostConfigure<RpcServerOptions>(options => options.ServerName ??= $"RpcServer_{Guid.NewGuid().ToString("N")[..5]}");
            services.TryAddSingleton<ILocalRpcServerDetails, LocalRpcServerDetails>();

            // Grain runtime (simplified for RPC; no thread-static RuntimeContext checks, since
            // RPC mode has no Orleans scheduler to maintain them across await points). RPC
            // activations receive this runtime through their activation service provider.
            services.TryAddSingleton<RpcGrainRuntime>();
            services.AddKeyedSingleton<IGrainRuntime>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => sp.GetRequiredService<RpcGrainRuntime>());

            // Grain factory and references: RpcGrainFactory is a public-API IGrainFactory
            // implementation over the RPC-owned (keyed "rpc") GrainReferenceActivator + the
            // keyed ("rpc") resolvers.
            services.TryAddSingleton<RpcGrainFactory>(sp => new RpcGrainFactory(
                sp.GetRequiredKeyedService<GrainReferenceActivator>("rpc"),
                sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                sp.GetRequiredKeyedService<GrainInterfaceTypeToGrainTypeResolver>("rpc")));

            // RPC-owned Orleans services are keyed by default. The explicit standalone API adds
            // compatibility aliases only when an application intentionally has no Orleans host.
            services.AddKeyedSingleton<IGrainFactory>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => sp.GetRequiredService<RpcGrainFactory>());

            // Use keyed singleton for RPC to avoid conflicts with Orleans client
            services.TryAddKeyedSingleton<GrainInterfaceTypeToGrainTypeResolver>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => new GrainInterfaceTypeToGrainTypeResolver(
                sp.GetRequiredKeyedService<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey)));

            // Server-side grain references: created via generated proxies when available so
            // GetGrain<T> stays typed; invoking them locally is unsupported (RPC servers have
            // no server-to-server messaging) and fails with a clear exception. Binding is
            // explicit, never name-based: the keyed ("rpc") GrainReferenceActivator contains
            // exactly the RPC provider, and no RPC provider or reference runtime is registered
            // unkeyed — in co-hosted processes the Orleans-owned unkeyed registrations stay
            // Orleans' (the keyed-DI boundary, not registration order, decides ownership).
            services.TryAddSingleton<RpcObserverRegistry>();
            services.TryAddSingleton<RpcServerGrainReferenceRuntime>(sp => new RpcServerGrainReferenceRuntime(
                sp.GetRequiredService<ILogger<RpcServerGrainReferenceRuntime>>(),
                sp.GetRequiredKeyedService<GrainReferenceActivator>("rpc"),
                sp.GetRequiredService<GrainInterfaceTypeResolver>(),
                sp.GetRequiredService<RpcObserverRegistry>(),
                sp.GetRequiredService<Orleans.Serialization.Serializer>(),
                sp.GetRequiredService<RpcSerializationSessionFactory>(),
                sp.GetRequiredService<IOptions<RpcServerOptions>>()));
            services.AddKeyedSingleton<IGrainReferenceRuntime>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => sp.GetRequiredService<RpcServerGrainReferenceRuntime>());
            services.TryAddSingleton<RpcServerProxyProvider>();
            services.TryAddSingleton<RpcInterfaceVersionProvider>(sp => new RpcInterfaceVersionProvider(
                sp.GetRequiredKeyedService<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey)));
            services.TryAddSingleton<RpcServerGrainReferenceActivatorProvider>(sp => new RpcServerGrainReferenceActivatorProvider(
                sp,
                sp.GetRequiredService<RpcServerProxyProvider>(),
                sp.GetRequiredService<RpcInterfaceVersionProvider>(),
                sp.GetRequiredKeyedService<GrainPropertiesResolver>(RpcServiceProviderExtensions.ServiceKey)));
            services.AddKeyedSingleton<GrainReferenceActivator>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => new GrainReferenceActivator(
                sp,
                new IGrainReferenceActivatorProvider[] { sp.GetRequiredService<RpcServerGrainReferenceActivatorProvider>() }));

            // Simplified activation directory (no distribution needed)
            services.TryAddSingleton<RpcActivationDirectory>();

            // Grain activation - simplified for RPC mode
            services.TryAddSingleton<RpcCatalog>();
            services.AddFromExisting<ILifecycleParticipant<IRpcServerLifecycle>, RpcCatalog>();

            // Scoped to a grain activation
            services.AddScoped<IGrainContext>(sp => throw new InvalidOperationException("Grain context must be set during activation"));

            // Type metadata: the RPC manifest is built from the public provider SPI
            // (IGrainPropertiesProvider / IGrainInterfacePropertiesProvider + GrainTypeOptions).
            // Use keyed services to avoid overriding an Orleans client's manifest provider.
            services.AddKeyedSingleton<RpcManifestProvider>(RpcServiceProviderExtensions.ServiceKey);
            services.AddKeyedSingleton<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => sp.GetRequiredKeyedService<RpcManifestProvider>(RpcServiceProviderExtensions.ServiceKey));
            // Register GrainClassMap as keyed to avoid conflicts with Orleans
            services.AddKeyedSingleton<GrainClassMap>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => sp.GetRequiredKeyedService<RpcManifestProvider>(RpcServiceProviderExtensions.ServiceKey).GrainTypeMap);
            services.AddSingleton<GrainTypeResolver>();
            services.AddSingleton<IGrainTypeProvider, AttributeGrainTypeProvider>();
            // Register GrainPropertiesResolver as keyed service for RPC
            services.AddKeyedSingleton<GrainPropertiesResolver>(RpcServiceProviderExtensions.ServiceKey, (sp, key) =>
                new GrainPropertiesResolver(
                    sp.GetRequiredKeyedService<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey)
                ));
            services.AddSingleton<GrainInterfaceTypeResolver>();
            services.AddSingleton<IGrainInterfaceTypeProvider, AttributeGrainInterfaceTypeProvider>();

            // Manifest property providers: public Orleans attribute providers plus RPC-owned
            // replacements for the Orleans-internal ones (type names, implemented interfaces,
            // attribute-declared interface properties such as [Version]).
            services.AddSingleton<IGrainPropertiesProvider, AttributeGrainPropertiesProvider>();
            services.AddSingleton<IGrainPropertiesProvider, AttributeGrainBindingsProvider>();
            services.AddSingleton<IGrainPropertiesProvider, RpcTypeNameGrainPropertiesProvider>();
            services.AddSingleton<IGrainPropertiesProvider, RpcImplementedInterfaceProvider>();
            services.AddSingleton<IGrainInterfacePropertiesProvider, RpcTypeNameGrainPropertiesProvider>();
            services.AddSingleton<IGrainInterfacePropertiesProvider, RpcAttributeGrainInterfacePropertiesProvider>();

            // Configure GrainTypeOptions from TypeManifestOptions
            services.TryAddSingleton<IConfigureOptions<GrainTypeOptions>, RpcGrainTypeOptionsProvider>();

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

            // See the client registration: first refusal is required for observer interfaces,
            // and the codec preserves ordinary unkeyed Orleans binding outside RPC scopes.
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

            // RPC Server
            services.TryAddSingleton<RpcServer>(sp => new RpcServer(
                sp.GetRequiredService<ILogger<RpcServer>>(),
                sp.GetRequiredService<ILocalRpcServerDetails>(),
                sp.GetRequiredService<IOptions<RpcServerOptions>>(),
                sp.GetRequiredService<IRpcTransportFactory>(),
                sp.GetRequiredService<IRpcServerLifecycle>(),
                sp.GetRequiredService<RpcCatalog>(),
                sp.GetRequiredService<Orleans.Serialization.Serializer>(),
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetRequiredKeyedService<IClusterManifestProvider>(RpcServiceProviderExtensions.ServiceKey),
                sp.GetRequiredKeyedService<GrainInterfaceTypeToGrainTypeResolver>(RpcServiceProviderExtensions.ServiceKey),
                sp.GetRequiredService<RpcObserverRegistry>(),
                sp));
            services.AddFromExisting<ILifecycleParticipant<IRpcServerLifecycle>, RpcServer>();

            // RPC Transport abstraction
            services.TryAddSingleton<IRpcTransportFactory, DefaultRpcTransportFactory>();

            // RPC Protocol
            services.TryAddSingleton<Protocol.RpcMessageSerializer>();

            // TypeConverter for manifest provider
            services.TryAddSingleton<TypeConverter>();

            // Adapter to provide ILocalSiloDetails from RPC server details.
            services.AddKeyedSingleton<ILocalSiloDetails>(RpcServiceProviderExtensions.ServiceKey, (sp, key) => new RpcSiloDetailsAdapter(sp.GetRequiredService<ILocalRpcServerDetails>()));
            services.AddSingleton<RpcServerServiceRegistrationValidator>();
        }

        internal static void AddStandaloneServices(IRpcServerBuilder builder)
        {
            var services = builder.Services;
            var state = RpcStandaloneRegistrationState.GetOrAdd(services);
            if (state.IsStandalone)
            {
                return;
            }

            var start = services.Count;

            services.AddSingleton<IGrainRuntime>(sp => sp.GetRequiredRpcService<IGrainRuntime>());
            services.AddSingleton<IGrainFactory>(sp => sp.GetRequiredRpcGrainFactory());
            services.AddSingleton<GrainReferenceActivator>(sp => sp.GetRequiredRpcService<GrainReferenceActivator>());
            services.AddSingleton<GrainClassMap>(sp => sp.GetRequiredRpcService<GrainClassMap>());
            services.AddSingleton<GrainPropertiesResolver>(sp => sp.GetRequiredRpcService<GrainPropertiesResolver>());
            services.AddSingleton<IClusterManifestProvider>(sp => sp.GetRequiredRpcService<IClusterManifestProvider>());
            services.AddSingleton<ILocalSiloDetails>(sp => sp.GetRequiredRpcService<ILocalSiloDetails>());

            state.Enable(services.Skip(start));
        }

        private class AllowGranvilleTypes : ITypeNameFilter
        {
            public bool? IsTypeNameAllowed(string typeName, string assemblyName)
            {
                if (assemblyName is { Length: > 0 } && assemblyName.Contains("Orleans"))
                {
                    return true;
                }

                return null;
            }
        }

        private class RpcSiloDetailsAdapter : ILocalSiloDetails
        {
            private readonly ILocalRpcServerDetails _rpcServerDetails;
            private readonly SiloAddress _siloAddress;

            public RpcSiloDetailsAdapter(ILocalRpcServerDetails rpcServerDetails)
            {
                _rpcServerDetails = rpcServerDetails;
                // Create a pseudo SiloAddress from RPC server details
                _siloAddress = SiloAddress.New(_rpcServerDetails.ServerEndpoint, 0);
            }

            public string Name => _rpcServerDetails.ServerName;
            public SiloAddress SiloAddress => _siloAddress;
            public SiloAddress GatewayAddress => _siloAddress;
            public string ClusterId => "rpc-cluster";
            public string DnsHostName => _rpcServerDetails.ServerEndpoint.Address.ToString();
            public IPEndPoint SiloListeningEndpoint => _rpcServerDetails.ServerEndpoint;
            public IPEndPoint GatewayListeningEndpoint => _rpcServerDetails.ServerEndpoint;
        }

        private class ServicesAdded { }
    }
}
