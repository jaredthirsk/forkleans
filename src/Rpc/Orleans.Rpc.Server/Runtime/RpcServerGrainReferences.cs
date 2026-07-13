using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Granville.Rpc.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.CodeGeneration;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization.Cloning;
using Orleans.Serialization.Configuration;
using Orleans.Serialization.Invocation;
using Orleans.Serialization.Serializers;
using Orleans.Serialization.TypeSystem;
using Orleans.Serialization;

namespace Granville.Rpc.Runtime
{
    /// <summary>
    /// Server-side <see cref="IGrainReferenceRuntime"/>. Grain references can be created on an
    /// RPC server (e.g. to hand out or compare ids), but invoking them locally is not supported
    /// — the fork's Orleans-internal plumbing threw <c>NotImplementedException("Use RPC
    /// transport directly")</c> from the same position; this implementation preserves that
    /// contract on public APIs with a clearer exception.
    /// </summary>
    internal sealed class RpcServerGrainReferenceRuntime : IGrainReferenceRuntime
    {
        private readonly ILogger<RpcServerGrainReferenceRuntime> _logger;
        private readonly GrainReferenceActivator _referenceActivator;
        private readonly GrainInterfaceTypeResolver _interfaceTypeResolver;
        private readonly RpcObserverRegistry _observerRegistry;
        private readonly Serializer _serializer;
        private readonly RpcSerializationSessionFactory _sessionFactory;
        private readonly int _observerResponseTimeoutMs;

        public RpcServerGrainReferenceRuntime(
            ILogger<RpcServerGrainReferenceRuntime> logger,
            GrainReferenceActivator referenceActivator,
            GrainInterfaceTypeResolver interfaceTypeResolver,
            RpcObserverRegistry observerRegistry,
            Serializer serializer,
            RpcSerializationSessionFactory sessionFactory,
            IOptions<RpcServerOptions> serverOptions)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _referenceActivator = referenceActivator ?? throw new ArgumentNullException(nameof(referenceActivator));
            _interfaceTypeResolver = interfaceTypeResolver ?? throw new ArgumentNullException(nameof(interfaceTypeResolver));
            _observerRegistry = observerRegistry ?? throw new ArgumentNullException(nameof(observerRegistry));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
            _observerResponseTimeoutMs = serverOptions?.Value.ObserverResponseTimeoutMs
                ?? throw new ArgumentNullException(nameof(serverOptions));
            if (_observerResponseTimeoutMs <= 0)
            {
                throw new OrleansConfigurationException(
                    $"{nameof(RpcServerOptions)}.{nameof(RpcServerOptions.ObserverResponseTimeoutMs)} must be greater than 0; got {_observerResponseTimeoutMs}.");
            }
        }

        public async ValueTask<T> InvokeMethodAsync<T>(GrainReference reference, IInvokable request, InvokeMethodOptions options)
        {
            try
            {
                if (IsOneWay(options))
                {
                    StartOneWayObserverInvocation(reference, request);
                    return default!;
                }

                var response = await InvokeTwoWayObserverAsync(reference, request).ConfigureAwait(false);
                try
                {
                    return response.GetResult<T>();
                }
                finally
                {
                    response.Dispose();
                }
            }
            finally
            {
                request.Dispose();
            }
        }

        public async ValueTask InvokeMethodAsync(GrainReference reference, IInvokable request, InvokeMethodOptions options)
        {
            try
            {
                if (IsOneWay(options))
                {
                    StartOneWayObserverInvocation(reference, request);
                    return;
                }

                var response = await InvokeTwoWayObserverAsync(reference, request).ConfigureAwait(false);
                try
                {
                    response.ThrowIfExceptionResponse();
                }
                finally
                {
                    response.Dispose();
                }
            }
            finally
            {
                request.Dispose();
            }
        }

        public void InvokeMethod(GrainReference reference, IInvokable request, InvokeMethodOptions options)
        {
            try
            {
                StartOneWayObserverInvocation(reference, request);
            }
            finally
            {
                request.Dispose();
            }
        }

        private void StartOneWayObserverInvocation(GrainReference reference, IInvokable request)
        {
            var (interfaceType, method) = ValidateObserverInvocation(reference, request, requiresResponse: false);
            var payload = _sessionFactory.SerializeWithIsolatedSession<object>(_serializer, request);
            var observerRequest = new Protocol.RpcObserverRequest
            {
                ObserverId = reference.GrainId,
                InterfaceType = reference.InterfaceType,
                InvokablePayload = payload,
                ResponseExpected = false
            };

            if (!_observerRegistry.TryGetConnection(reference.GrainId, out var connection))
            {
                _logger.LogWarning(
                    "Dropping one-way observer callback {Interface}.{Method} for unregistered or disconnected target {ObserverId}",
                    interfaceType.FullName,
                    method.Name,
                    reference.GrainId);
                return;
            }

            var deliveryMode = RpcDeliveryModeResolver.Resolve(method);
            try
            {
                _ = ObserveSendAsync(
                    connection!.SendObserverAsync(observerRequest, deliveryMode),
                    reference.GrainId,
                    interfaceType.FullName ?? interfaceType.Name,
                    method.Name);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to initiate one-way observer callback send to {ObserverId}", reference.GrainId);
            }
        }

        private async Task<Response> InvokeTwoWayObserverAsync(GrainReference reference, IInvokable request)
        {
            var (interfaceType, method) = ValidateObserverInvocation(reference, request, requiresResponse: true);
            var payload = _sessionFactory.SerializeWithIsolatedSession<object>(_serializer, request);
            var observerRequest = new Protocol.RpcObserverRequest
            {
                ObserverId = reference.GrainId,
                InterfaceType = reference.InterfaceType,
                InvokablePayload = payload,
                ResponseExpected = true
            };

            if (!_observerRegistry.TryGetConnection(reference.GrainId, out var connection))
            {
                throw new InvalidOperationException(
                    $"Awaited observer callback {interfaceType.FullName}.{method.Name} cannot reach {reference.GrainId}: " +
                    "the client is not registered or has disconnected.");
            }

            var timeout = request.GetDefaultResponseTimeout()
                ?? TimeSpan.FromMilliseconds(_observerResponseTimeoutMs);
            var wireResponse = await connection!.SendObserverWithResponseAsync(
                observerRequest,
                RpcDeliveryModeResolver.Resolve(method),
                timeout).ConfigureAwait(false);
            if (!wireResponse.Success)
            {
                throw new InvalidOperationException(
                    $"Awaited observer callback {interfaceType.FullName}.{method.Name} to {reference.GrainId} was rejected by the client: " +
                    wireResponse.ErrorMessage);
            }

            try
            {
                return _sessionFactory.DeserializeWithIsolatedSession<Response>(_serializer, wireResponse.Payload);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Awaited observer callback {interfaceType.FullName}.{method.Name} returned an invalid response payload.",
                    exception);
            }
        }

        private static (Type InterfaceType, MethodInfo Method) ValidateObserverInvocation(
            GrainReference reference,
            IInvokable request,
            bool requiresResponse)
        {
            var interfaceType = request.GetInterfaceType();
            var method = request.GetMethod();
            if (!Protocol.RpcObserverId.TryParse(reference.GrainId, out _, out _)
                || interfaceType is null
                || !typeof(IGrainObserver).IsAssignableFrom(interfaceType)
                || method is null
                || !IsSupportedObserverReturnType(method.ReturnType)
                || (requiresResponse && method.ReturnType == typeof(void)))
            {
                throw InvocationNotSupported(reference);
            }

            return (interfaceType, method);
        }

        private static bool IsOneWay(InvokeMethodOptions options)
            => (options & InvokeMethodOptions.OneWay) != 0;

        private static bool IsSupportedObserverReturnType(Type returnType)
            => returnType == typeof(void)
                || returnType == typeof(Task)
                || returnType == typeof(ValueTask)
                || (returnType.IsGenericType
                    && (returnType.GetGenericTypeDefinition() == typeof(Task<>)
                        || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)));

        private async Task ObserveSendAsync(Task send, GrainId observerId, string interfaceName, string methodName)
        {
            try
            {
                await send.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Observer callback send {Interface}.{Method} to {ObserverId} failed",
                    interfaceName,
                    methodName,
                    observerId);
            }
        }

        public object Cast(IAddressable grain, Type interfaceType)
        {
            if (interfaceType.IsAssignableFrom(grain.GetType()))
            {
                return grain;
            }

            var interfaceTypeId = _interfaceTypeResolver.GetGrainInterfaceType(interfaceType);
            return _referenceActivator.CreateReference(grain.GetGrainId(), interfaceTypeId);
        }

        private static NotSupportedException InvocationNotSupported(GrainReference reference)
            => new($"Invoking grain reference {reference.GrainId} from RPC server-side code is not supported: "
                + "RPC servers dispatch incoming requests directly and have no server-to-server grain messaging. "
                + "Use the RPC transport (a client connection) to call grains on other servers.");
    }

    /// <summary>
    /// Server-side grain reference used when no generated proxy is available for an interface
    /// (including untyped references).
    /// </summary>
    internal sealed class RpcServerGrainReference : GrainReference
    {
        public RpcServerGrainReference(GrainReferenceShared shared, IdSpan key) : base(shared, key)
        {
        }
    }

    /// <summary>
    /// Server-side reference activator: creates code-generated proxy references when available
    /// (so <c>GetGrain&lt;T&gt;</c> returns a <typeparamref name="T"/>-typed reference, as it did
    /// under the fork's Orleans-internal providers) and plain references for untyped requests.
    /// Requesting a typed reference with no generated proxy fails with an actionable error —
    /// binding is never name-based, and the RPC server has no Orleans silo to defer to.
    /// </summary>
    internal sealed class RpcServerGrainReferenceActivatorProvider : IGrainReferenceActivatorProvider
    {
        private readonly IServiceProvider _services;
        private readonly RpcServerProxyProvider _proxyProvider;
        private readonly RpcInterfaceVersionProvider _versionProvider;
        private readonly GrainPropertiesResolver _propertiesResolver;

        public RpcServerGrainReferenceActivatorProvider(
            IServiceProvider services,
            RpcServerProxyProvider proxyProvider,
            RpcInterfaceVersionProvider versionProvider,
            GrainPropertiesResolver propertiesResolver)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
            _proxyProvider = proxyProvider ?? throw new ArgumentNullException(nameof(proxyProvider));
            _versionProvider = versionProvider ?? throw new ArgumentNullException(nameof(versionProvider));
            _propertiesResolver = propertiesResolver ?? throw new ArgumentNullException(nameof(propertiesResolver));
        }

        public bool TryGet(GrainType grainType, GrainInterfaceType interfaceType, out IGrainReferenceActivator activator)
        {
            if (interfaceType.IsDefault)
            {
                activator = new PlainReferenceActivator(CreateShared(grainType, interfaceType));
                return true;
            }

            if (_proxyProvider.TryGet(interfaceType, out var proxyType))
            {
                activator = new ProxyReferenceActivator(proxyType, CreateShared(grainType, interfaceType));
                return true;
            }

            // Throwing from TryGet (instead of returning false) is safe only because this
            // provider is the sole member of the keyed "rpc" GrainReferenceActivator and is
            // never registered as an unkeyed IGrainReferenceActivatorProvider: there is no
            // later provider in a chain to defer to. If this provider is ever registered in
            // a chained/unkeyed setup, this throw would deny later providers their turn —
            // return false there instead.
            throw new InvalidOperationException(
                $"No code-generated proxy is available for grain interface '{interfaceType}' (grain type '{grainType}'), " +
                "so a typed grain reference cannot be created. Ensure Orleans code generation runs on the assembly " +
                "declaring the interface (reference Microsoft.Orleans.Sdk) and that the assembly is part of this host's " +
                "serializer/manifest configuration.");
        }

        private GrainReferenceShared CreateShared(GrainType grainType, GrainInterfaceType interfaceType)
        {
            // The runtime is resolved by concrete type: the unkeyed IGrainReferenceRuntime
            // belongs to an Orleans host when co-hosted.
            var runtime = _services.GetRequiredService<RpcServerGrainReferenceRuntime>();
            var codecProvider = _services.GetRequiredService<CodecProvider>();
            var copyContextPool = _services.GetRequiredService<CopyContextPool>();

            // Mirror Orleans' GrainReferenceActivatorProvider: interface version from the
            // manifest, Unordered from the grain's properties.
            var interfaceVersion = interfaceType.IsDefault ? (ushort)0 : _versionProvider.GetLocalVersion(interfaceType);
            var unordered = _propertiesResolver.TryGetGrainProperties(grainType, out var properties)
                && properties.Properties.TryGetValue(WellKnownGrainTypeProperties.Unordered, out var unorderedString)
                && string.Equals("true", unorderedString, StringComparison.OrdinalIgnoreCase);

            return new GrainReferenceShared(
                grainType,
                interfaceType,
                interfaceVersion,
                runtime,
                unordered ? InvokeMethodOptions.Unordered : InvokeMethodOptions.None,
                codecProvider,
                copyContextPool,
                _services);
        }

        private sealed class PlainReferenceActivator : IGrainReferenceActivator
        {
            private readonly GrainReferenceShared _shared;

            public PlainReferenceActivator(GrainReferenceShared shared) => _shared = shared;

            public GrainReference CreateReference(GrainId grainId) => new RpcServerGrainReference(_shared, grainId.Key);
        }

        private sealed class ProxyReferenceActivator : IGrainReferenceActivator
        {
            private readonly GrainReferenceShared _shared;
            private readonly Func<GrainReferenceShared, IdSpan, GrainReference> _create;

            public ProxyReferenceActivator(Type proxyType, GrainReferenceShared shared)
            {
                _shared = shared;

                var ctor = proxyType.GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    new[] { typeof(GrainReferenceShared), typeof(IdSpan) })
                    ?? throw new InvalidOperationException($"Proxy type {proxyType} missing expected constructor");

                var method = new DynamicMethod(proxyType.Name + "_Create", typeof(GrainReference),
                    new[] { typeof(GrainReferenceShared), typeof(IdSpan) });
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Newobj, ctor);
                il.Emit(OpCodes.Ret);
                _create = method.CreateDelegate<Func<GrainReferenceShared, IdSpan, GrainReference>>();
            }

            public GrainReference CreateReference(GrainId grainId) => _create(_shared, grainId.Key);
        }
    }

    /// <summary>
    /// Maps a <see cref="GrainInterfaceType"/> to the corresponding code-generated proxy type,
    /// built from the public <see cref="TypeManifestOptions.InterfaceProxies"/> manifest
    /// (server-side counterpart of the client's <c>RpcProxyProvider</c>; replaces Orleans'
    /// internal <c>RpcProvider</c>).
    /// </summary>
    internal sealed class RpcServerProxyProvider
    {
        private readonly TypeConverter _typeConverter;
        private readonly Dictionary<GrainInterfaceType, Type> _mapping;

        public RpcServerProxyProvider(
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
