using System;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.CodeGeneration;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Serialization.Cloning;
using Orleans.Serialization.Serializers;

namespace Granville.Rpc
{
    /// <summary>
    /// Provides RPC grain reference activators. Binds every grain/interface pair — typed
    /// references get the code-generated proxy when one is available, untyped references and
    /// proxy-less interfaces get a plain <see cref="RpcGrainReference"/>. Binding is never
    /// name-based: this provider is only ever consulted through the RPC-owned (keyed
    /// <c>"rpc"</c>) <see cref="GrainReferenceActivator"/>, so in Orleans-coexistence hosts
    /// the keyed-DI boundary — not a type-name convention — decides which system binds a
    /// reference.
    /// </summary>
    internal sealed class RpcGrainReferenceActivatorProvider : IGrainReferenceActivatorProvider
    {
        private readonly IServiceProvider _services;
        private readonly RpcProxyProvider _rpcProxyProvider;
        private readonly RpcInterfaceVersionProvider _interfaceVersionProvider;
        private readonly GranvilleRpcProvider _granvilleRpcProvider;

        public RpcGrainReferenceActivatorProvider(
            IServiceProvider services,
            RpcProxyProvider rpcProxyProvider,
            RpcInterfaceVersionProvider interfaceVersionProvider,
            GranvilleRpcProvider granvilleRpcProvider)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
            _rpcProxyProvider = rpcProxyProvider ?? throw new ArgumentNullException(nameof(rpcProxyProvider));
            _interfaceVersionProvider = interfaceVersionProvider ?? throw new ArgumentNullException(nameof(interfaceVersionProvider));
            _granvilleRpcProvider = granvilleRpcProvider ?? throw new ArgumentNullException(nameof(granvilleRpcProvider));
        }

        public bool TryGet(GrainType grainType, GrainInterfaceType interfaceType, out IGrainReferenceActivator activator)
        {
            var logger = _services.GetService<ILogger<RpcGrainReferenceActivatorProvider>>();

            // Untyped references (IGrainFactory.GetGrain(GrainId)): previously handled by
            // Orleans' internal UntypedGrainReferenceActivatorProvider; RPC creates a plain
            // RpcGrainReference bound to the RPC runtime.
            if (interfaceType.IsDefault)
            {
                activator = new RpcGrainReferenceActivator(_services, grainType, interfaceType, _interfaceVersionProvider);
                return true;
            }

            var interfaceTypeStr = interfaceType.ToString();

            // Resolve the correct grain type from the interface type: callers may pass a
            // placeholder grain type (like "rpc"), so prefer the RPC manifest mapping.
            var resolvedGrainType = grainType;
            try
            {
                var interfaceToTypeResolver = _services.GetRequiredKeyedService<GrainInterfaceTypeToGrainTypeResolver>("rpc");
                if (interfaceToTypeResolver.TryGetGrainType(interfaceType, out var correctGrainType))
                {
                    resolvedGrainType = correctGrainType;
                }
                else
                {
                    logger?.LogDebug("Could not resolve grain type for interface {InterfaceType}, using original grain type {GrainType}",
                        interfaceTypeStr, grainType);
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Error resolving grain type for interface {InterfaceType}, using original grain type {GrainType}",
                    interfaceTypeStr, grainType);
            }

            // First check Granville-generated proxies, then the manifest-derived proxy map.
            if (_granvilleRpcProvider.TryGet(interfaceType, out var proxyType)
                || _rpcProxyProvider.TryGet(interfaceType, out proxyType))
            {
                logger?.LogDebug("Found proxy {ProxyType} for interface {InterfaceType}", proxyType.FullName, interfaceTypeStr);
                activator = new ProxyWithRpcReferenceActivator(_services, resolvedGrainType, interfaceType, proxyType, _interfaceVersionProvider);
                return true;
            }

            logger?.LogWarning("No proxy found for interface {InterfaceType}, falling back to RpcGrainReference without proxy", interfaceTypeStr);
            activator = new RpcGrainReferenceActivator(_services, grainType, interfaceType, _interfaceVersionProvider);
            return true;
        }

        /// <summary>
        /// Activator that creates code-generated proxies backed by the RPC reference runtime.
        /// </summary>
        private sealed class ProxyWithRpcReferenceActivator : IGrainReferenceActivator
        {
            private readonly IServiceProvider _services;
            private readonly GrainType _grainType;
            private readonly GrainInterfaceType _interfaceType;
            private readonly Type _proxyType;
            private readonly RpcInterfaceVersionProvider _versionProvider;
            private readonly Func<GrainReferenceShared, IdSpan, GrainReference> _createProxy;

            public ProxyWithRpcReferenceActivator(
                IServiceProvider services,
                GrainType grainType,
                GrainInterfaceType interfaceType,
                Type proxyType,
                RpcInterfaceVersionProvider versionProvider)
            {
                _services = services;
                _grainType = grainType;
                _interfaceType = interfaceType;
                _proxyType = proxyType;
                _versionProvider = versionProvider;

                // Prepare the proxy constructor
                var ctor = _proxyType.GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    new[] { typeof(GrainReferenceShared), typeof(IdSpan) })
                    ?? throw new InvalidOperationException($"Proxy type {_proxyType} missing expected constructor");

                // Create a dynamic method for fast instantiation
                var method = new DynamicMethod(_proxyType.Name + "_Create", typeof(GrainReference),
                    new[] { typeof(GrainReferenceShared), typeof(IdSpan) });
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Newobj, ctor);
                il.Emit(OpCodes.Ret);
                _createProxy = method.CreateDelegate<Func<GrainReferenceShared, IdSpan, GrainReference>>();
            }

            public GrainReference CreateReference(GrainId grainId)
            {
                // Create the GrainReferenceShared for an RPC-backed reference. The runtime is
                // resolved by concrete type: the unkeyed IGrainReferenceRuntime belongs to the
                // Orleans client in coexistence hosts.
                var grainReferenceRuntime = _services.GetRequiredService<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>();
                var codecProvider = _services.GetRequiredService<CodecProvider>();
                var copyContextPool = _services.GetRequiredService<CopyContextPool>();

                var interfaceVersion = _versionProvider.GetLocalVersion(_interfaceType);
                var shared = new GrainReferenceShared(
                    _grainType,
                    _interfaceType,
                    interfaceVersion,
                    grainReferenceRuntime,
                    InvokeMethodOptions.None,
                    codecProvider,
                    copyContextPool,
                    _services);

                // Create the generated proxy; it dispatches through the RPC runtime.
                return _createProxy(shared, grainId.Key);
            }
        }

        /// <summary>
        /// Fallback activator that creates RpcGrainReference instances (no proxy).
        /// </summary>
        private sealed class RpcGrainReferenceActivator : IGrainReferenceActivator
        {
            private readonly IServiceProvider _services;
            private readonly GrainType _grainType;
            private readonly GrainInterfaceType _interfaceType;
            private readonly RpcInterfaceVersionProvider _versionProvider;

            public RpcGrainReferenceActivator(
                IServiceProvider services,
                GrainType grainType,
                GrainInterfaceType interfaceType,
                RpcInterfaceVersionProvider versionProvider)
            {
                _services = services;
                _grainType = grainType;
                _interfaceType = interfaceType;
                _versionProvider = versionProvider;
            }

            public GrainReference CreateReference(GrainId grainId)
            {
                // Lazily get services to avoid circular dependencies; the runtime is resolved
                // by concrete type (the unkeyed IGrainReferenceRuntime belongs to the Orleans
                // client in coexistence hosts).
                var grainReferenceRuntime = _services.GetRequiredService<Granville.Rpc.Runtime.RpcGrainReferenceRuntime>();
                var codecProvider = _services.GetRequiredService<CodecProvider>();
                var copyContextPool = _services.GetRequiredService<CopyContextPool>();
                var rpcClient = _services.GetRequiredService<OutsideRpcClient>();
                var serializer = _services.GetRequiredService<Serializer>();
                var referenceLogger = _services.GetRequiredService<ILogger<RpcGrainReference>>();

                var interfaceVersion = _versionProvider.GetLocalVersion(_interfaceType);

                var shared = new GrainReferenceShared(
                    _grainType,
                    _interfaceType,
                    interfaceVersion,
                    grainReferenceRuntime,
                    InvokeMethodOptions.None,
                    codecProvider,
                    copyContextPool,
                    _services);

                return new RpcGrainReference(shared, grainId.Key, referenceLogger, rpcClient, serializer,
                    rpcClient.AsyncEnumerableManager);
            }
        }
    }
}
