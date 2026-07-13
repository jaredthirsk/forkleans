using System;
using Microsoft.Extensions.DependencyInjection;
using Granville.Rpc.Hosting;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.Serializers;

namespace Granville.Rpc.Serialization;

/// <summary>
/// Surrogate for an observer reference crossing an RPC serialization boundary.
/// </summary>
[GenerateSerializer]
public struct RpcObserverReferenceSurrogate
{
    /// <summary>
    /// Gets or sets the observer address.
    /// </summary>
    [Id(0)]
    public GrainId GrainId;

    /// <summary>
    /// Gets or sets the observer interface id.
    /// </summary>
    [Id(1)]
    public GrainInterfaceType GrainInterfaceType;
}

/// <summary>
/// Supplies context-aware codecs for typed <see cref="IGrainObserver"/> interfaces.
/// </summary>
public sealed class RpcObserverReferenceCodecProvider : ISpecializableCodec
{
    private readonly IServiceProvider _serviceProvider;

    /// <summary>
    /// Initializes a new provider.
    /// </summary>
    public RpcObserverReferenceCodecProvider(IServiceProvider serviceProvider)
        => _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));

    /// <inheritdoc />
    public bool IsSupportedType(Type type)
        => type.IsInterface && typeof(IGrainObserver).IsAssignableFrom(type);

    /// <inheritdoc />
    public IFieldCodec GetSpecializedCodec(Type type)
        => (IFieldCodec)ActivatorUtilities.CreateInstance(
            _serviceProvider,
            typeof(RpcObserverReferenceCodec<>).MakeGenericType(type));
}

internal sealed class RpcObserverReferenceCodec<TObserver>
    : GeneralizedReferenceTypeSurrogateCodec<TObserver, RpcObserverReferenceSurrogate>
    where TObserver : class, IGrainObserver
{
    private readonly IServiceProvider _serviceProvider;

    public RpcObserverReferenceCodec(
        IServiceProvider serviceProvider,
        IValueSerializer<RpcObserverReferenceSurrogate> surrogateSerializer)
        : base(surrogateSerializer)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
    }

    public override TObserver ConvertFromSurrogate(ref RpcObserverReferenceSurrogate surrogate)
    {
        var factory = RpcSerializationSessionFactory.IsRpcScopeActive
            ? _serviceProvider.GetRequiredKeyedService<IGrainFactory>(RpcServiceProviderExtensions.ServiceKey)
            : _serviceProvider.GetRequiredService<IGrainFactory>();
        return (TObserver)factory.GetGrain(surrogate.GrainId, surrogate.GrainInterfaceType);
    }

    public override void ConvertToSurrogate(TObserver value, ref RpcObserverReferenceSurrogate surrogate)
    {
        if (value is not GrainReference reference)
        {
            throw new NotSupportedException(
                $"IGrainObserver parameters must be a grain reference, not {value?.GetType().FullName ?? "null"}. " +
                "Call CreateObjectReference before passing a local observer to an RPC grain.");
        }

        surrogate.GrainId = reference.GrainId;
        surrogate.GrainInterfaceType = reference.InterfaceType;
    }
}
