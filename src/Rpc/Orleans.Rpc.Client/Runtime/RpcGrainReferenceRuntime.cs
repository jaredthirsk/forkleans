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
    internal class RpcGrainReferenceRuntime : IGrainReferenceRuntime
    {
        private readonly ILogger<RpcGrainReferenceRuntime> _logger;
        private readonly Orleans.Runtime.GrainReferenceRuntime _orleansGrainReferenceRuntime;
        private readonly GrainReferenceActivator _referenceActivator;
        private readonly GrainInterfaceTypeResolver _interfaceTypeResolver;
        private readonly OutsideRpcClient _rpcClient;

        public RpcGrainReferenceRuntime(
            ILogger<RpcGrainReferenceRuntime> logger,
            Orleans.Runtime.GrainReferenceRuntime orleansGrainReferenceRuntime,
            GrainReferenceActivator referenceActivator,
            GrainInterfaceTypeResolver interfaceTypeResolver,
            OutsideRpcClient rpcClient)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _orleansGrainReferenceRuntime = orleansGrainReferenceRuntime ?? throw new ArgumentNullException(nameof(orleansGrainReferenceRuntime));
            _referenceActivator = referenceActivator ?? throw new ArgumentNullException(nameof(referenceActivator));
            _interfaceTypeResolver = interfaceTypeResolver ?? throw new ArgumentNullException(nameof(interfaceTypeResolver));
            _rpcClient = rpcClient ?? throw new ArgumentNullException(nameof(rpcClient));
        }

        public async ValueTask<T> InvokeMethodAsync<T>(GrainReference reference, IInvokable request, InvokeMethodOptions options)
        {
            if (reference.Runtime != this)
            {
                // Fall back to Orleans runtime for non-RPC grains
                return await _orleansGrainReferenceRuntime.InvokeMethodAsync<T>(reference, request, options);
            }

            var response = await InvokeRpcAsync(reference, request);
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
            if (reference.Runtime != this)
            {
                // Fall back to Orleans runtime for non-RPC grains
                await _orleansGrainReferenceRuntime.InvokeMethodAsync(reference, request, options);
                return;
            }

            var response = await InvokeRpcAsync(reference, request);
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
            if (reference.Runtime != this)
            {
                // Fall back to Orleans runtime for non-RPC grains
                _orleansGrainReferenceRuntime.InvokeMethod(reference, request, options);
                return;
            }

            // One-way call: the invokable is serialized before InvokeRpcAsync's first await,
            // so it is safe to return without awaiting the response.
            var methodName = request.GetMethodName();
            var grainId = reference.GrainId;
            var invocation = InvokeRpcAsync(reference, request);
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

        private Task<Response> InvokeRpcAsync(GrainReference reference, IInvokable request)
        {
            var zoneId = (reference as RpcGrainReference)?.ZoneId;
            return _rpcClient.InvokeAsync(reference.GrainId, reference.InterfaceType, request, zoneId);
        }

        public object Cast(IAddressable grain, Type interfaceType)
        {
            var grainId = grain.GetGrainId();

            // If it's already the correct type, return as-is
            if (grain is GrainReference grainRef && interfaceType.IsAssignableFrom(grain.GetType()))
            {
                return grain;
            }

            // For RPC grains, ensure we create RpcGrainReference but let Orleans proxies handle the interface
            var interfaceTypeId = _interfaceTypeResolver.GetGrainInterfaceType(interfaceType);

            // Check if this is an RPC interface
            var interfaceTypeStr = interfaceTypeId.ToString();
            if (interfaceTypeStr.Contains("Rpc", StringComparison.Ordinal) ||
                interfaceTypeStr.StartsWith("Shooter.", StringComparison.Ordinal))
            {
                // Let the reference activator create the appropriate proxy
                return _referenceActivator.CreateReference(grainId, interfaceTypeId);
            }

            // Fall back to Orleans casting for non-RPC interfaces
            return _orleansGrainReferenceRuntime.Cast(grain, interfaceType);
        }
    }
}
