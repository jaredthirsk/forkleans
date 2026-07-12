using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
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
        private readonly GrainReferenceActivator _referenceActivator;
        private readonly GrainInterfaceTypeResolver _interfaceTypeResolver;

        public RpcServerGrainReferenceRuntime(
            GrainReferenceActivator referenceActivator,
            GrainInterfaceTypeResolver interfaceTypeResolver)
        {
            _referenceActivator = referenceActivator ?? throw new ArgumentNullException(nameof(referenceActivator));
            _interfaceTypeResolver = interfaceTypeResolver ?? throw new ArgumentNullException(nameof(interfaceTypeResolver));
        }

        public ValueTask<T> InvokeMethodAsync<T>(GrainReference reference, IInvokable request, InvokeMethodOptions options)
            => throw InvocationNotSupported(reference);

        public ValueTask InvokeMethodAsync(GrainReference reference, IInvokable request, InvokeMethodOptions options)
            => throw InvocationNotSupported(reference);

        public void InvokeMethod(GrainReference reference, IInvokable request, InvokeMethodOptions options)
            => throw InvocationNotSupported(reference);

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
