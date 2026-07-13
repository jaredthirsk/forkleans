using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.CodeGeneration;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization.Invocation;

namespace Granville.Rpc.Runtime
{
    /// <summary>
    /// RPC-specific implementation of IGrainReferenceRuntime that ships the Orleans generated
    /// invokable over the RPC transport. The invokable carries the method identity (including
    /// overload resolution) and the typed arguments; the server deserializes it, binds it to
    /// the target activation and executes it.
    /// </summary>
    /// <remarks>
    /// This runtime is only ever invoked through <see cref="GrainReferenceShared"/> instances
    /// that RPC itself constructed (proxy dispatch goes through the reference's shared runtime),
    /// so every invoke takes the RPC path unconditionally. There is no fallback to Orleans'
    /// grain-reference runtime: in Orleans-coexistence hosts, Orleans-created references carry
    /// Orleans' own runtime and never reach this class.
    /// </remarks>
    internal class RpcGrainReferenceRuntime : IGrainReferenceRuntime
    {
        private readonly ILogger<RpcGrainReferenceRuntime> _logger;
        private readonly GrainReferenceActivator _referenceActivator;
        private readonly GrainInterfaceTypeResolver _interfaceTypeResolver;
        private readonly OutsideRpcClient _rpcClient;

        public RpcGrainReferenceRuntime(
            ILogger<RpcGrainReferenceRuntime> logger,
            GrainReferenceActivator referenceActivator,
            GrainInterfaceTypeResolver interfaceTypeResolver,
            OutsideRpcClient rpcClient)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _referenceActivator = referenceActivator ?? throw new ArgumentNullException(nameof(referenceActivator));
            _interfaceTypeResolver = interfaceTypeResolver ?? throw new ArgumentNullException(nameof(interfaceTypeResolver));
            _rpcClient = rpcClient ?? throw new ArgumentNullException(nameof(rpcClient));
        }

        public async ValueTask<T> InvokeMethodAsync<T>(GrainReference reference, IInvokable request, InvokeMethodOptions options)
        {
            var response = await InvokeRpcAsync(reference, request, options);
            try
            {
                return response.GetResult<T>();
            }
            finally
            {
                response.Dispose();
            }
        }

        public async ValueTask InvokeMethodAsync(GrainReference reference, IInvokable request, InvokeMethodOptions options)
        {
            var response = await InvokeRpcAsync(reference, request, options);
            try
            {
                response.ThrowIfExceptionResponse();
            }
            finally
            {
                response.Dispose();
            }
        }

        public void InvokeMethod(GrainReference reference, IInvokable request, InvokeMethodOptions options)
        {
            // One-way call: the invokable is serialized before InvokeRpcAsync's first await,
            // so it is safe to return without awaiting the response.
            var methodName = request.GetMethodName();
            var grainId = reference.GrainId;
            var invocation = InvokeRpcAsync(reference, request, options | InvokeMethodOptions.OneWay);
            _ = ObserveOneWayAsync(invocation, methodName, grainId);
        }

        private async Task ObserveOneWayAsync(Task<Response> invocation, string methodName, GrainId grainId)
        {
            try
            {
                (await invocation).Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error invoking one-way RPC method {MethodName} on grain {GrainId}", methodName, grainId);
            }
        }

        private Task<Response> InvokeRpcAsync(
            GrainReference reference,
            IInvokable request,
            InvokeMethodOptions options)
        {
            var zoneId = (reference as RpcGrainReference)?.ZoneId;
            var isOneWay = (options & InvokeMethodOptions.OneWay) != 0;
            return _rpcClient.InvokeAsync(reference.GrainId, reference.InterfaceType, request, zoneId, isOneWay);
        }

        public object Cast(IAddressable grain, Type interfaceType)
        {
            var grainId = grain.GetGrainId();

            // If it's already the correct type, return as-is
            if (grain is GrainReference && interfaceType.IsAssignableFrom(grain.GetType()))
            {
                return grain;
            }

            // Let the reference activator create the appropriate proxy. Non-RPC interfaces fail
            // inside the activator ("unable to find a provider"): casting an Orleans grain
            // through the RPC runtime is not supported — resolve the Orleans client instead.
            var interfaceTypeId = _interfaceTypeResolver.GetGrainInterfaceType(interfaceType);
            return _referenceActivator.CreateReference(grainId, interfaceTypeId);
        }
    }
}
