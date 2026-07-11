using System;
using Orleans;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.WireProtocol;

namespace Granville.Rpc.Serialization
{
    /// <summary>
    /// Codec that makes <see cref="GrainCancellationToken"/> explicitly unsupported over
    /// Granville RPC, with an actionable error instead of a dependency-injection failure.
    /// </summary>
    /// <remarks>
    /// Orleans' own codec (<c>GrainCancellationTokenCodec</c>) requires the internal
    /// <c>IGrainCancellationTokenRuntime</c>, which cannot be registered from outside Orleans
    /// after the fork exit. Restoring it would only restore <em>serialization</em>:
    /// cancellation propagation runs over Orleans' <c>ICancellationSourcesExtension</c> grain
    /// extension and silo messaging, which do not exist over RPC transports — so a
    /// GrainCancellationToken carried over RPC could never actually cancel anything. RPC
    /// cancellation uses plain <see cref="System.Threading.CancellationToken"/> parameters.
    /// Registered in <c>TypeManifestOptions.FieldCodecs</c> by both RPC hosts, which takes
    /// precedence over the Orleans codec discovered from <c>TypeManifestOptions.Serializers</c>.
    /// </remarks>
    public sealed class GrainCancellationTokenNotSupportedCodec : IFieldCodec<GrainCancellationToken>
    {
        void IFieldCodec<GrainCancellationToken>.WriteField<TBufferWriter>(ref Writer<TBufferWriter> writer, uint fieldIdDelta, Type expectedType, GrainCancellationToken value)
            => throw NotSupported();

        GrainCancellationToken IFieldCodec<GrainCancellationToken>.ReadValue<TInput>(ref Reader<TInput> reader, Field field)
            => throw NotSupported();

        private static NotSupportedException NotSupported()
            => new("GrainCancellationToken is not supported over Granville RPC: its cancellation propagation "
                + "requires Orleans silo messaging, which RPC transports do not provide. Use a "
                + "System.Threading.CancellationToken parameter on the grain method instead.");
    }
}
