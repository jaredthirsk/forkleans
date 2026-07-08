using System;
using System.Buffers;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.CodeGeneration;
using Orleans.Configuration;
using Orleans.GrainReferences;
using Orleans.Messaging;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Invocation;
using Orleans.Serialization.Session;

namespace Granville.Rpc
{
    /// <summary>
    /// RPC-specific implementation of IRuntimeClient for outside (client) use.
    /// </summary>
    internal sealed class OutsideRpcRuntimeClient : IRuntimeClient
    {
        private readonly ILogger<OutsideRpcRuntimeClient> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly TimeProvider _timeProvider;
        private readonly ILocalClientDetails _clientDetails;
        private readonly OutsideRpcClient _rpcClient;
        private TimeSpan _responseTimeout = TimeSpan.FromSeconds(30);
        private IInternalGrainFactory _internalGrainFactory;

        public OutsideRpcRuntimeClient(
            IServiceProvider serviceProvider,
            ILogger<OutsideRpcRuntimeClient> logger,
            TimeProvider timeProvider,
            ILocalClientDetails clientDetails,
            OutsideRpcClient rpcClient)
        {
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            _clientDetails = clientDetails ?? throw new ArgumentNullException(nameof(clientDetails));
            _rpcClient = rpcClient ?? throw new ArgumentNullException(nameof(rpcClient));
        }

        public TimeProvider TimeProvider => _timeProvider;

        public IInternalGrainFactory InternalGrainFactory => _internalGrainFactory ??= _serviceProvider.GetRequiredService<IGrainFactory>() as IInternalGrainFactory;

        public string CurrentActivationIdentity => _clientDetails.ClientId;

        public IServiceProvider ServiceProvider => _serviceProvider;

        private IGrainReferenceRuntime _grainReferenceRuntime;
        public IGrainReferenceRuntime GrainReferenceRuntime 
        { 
            get 
            {
                if (_grainReferenceRuntime == null)
                {
                    _grainReferenceRuntime = _serviceProvider.GetRequiredService<IGrainReferenceRuntime>();
                }
                return _grainReferenceRuntime;
            }
            private set
            {
                _grainReferenceRuntime = value;
            }
        }

        public TimeSpan GetResponseTimeout() => _responseTimeout;

        public void SetResponseTimeout(TimeSpan timeout) => _responseTimeout = timeout;

        /// <summary>
        /// Consume services from the service provider to break circular dependencies.
        /// This must be called after the DI container is fully built.
        /// </summary>
        public void ConsumeServices()
        {
            // Force initialization of the lazy property
            _ = this.GrainReferenceRuntime;
        }

        public void SendRequest(GrainReference target, IInvokable request, IResponseCompletionSource context, InvokeMethodOptions options)
        {
            try
            {
                _logger.LogTrace("SendRequest called for {Target} method {MethodName}", target, request.GetMethodName());

                // The invokable is serialized before InvokeAsync's first await, so it is safe
                // for the caller to release it once the response completes.
                var zoneId = (target as RpcGrainReference)?.ZoneId;
                var invocation = _rpcClient.InvokeAsync(target.GrainId, target.InterfaceType, request, zoneId);
                _ = CompleteAsync(invocation, context);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in SendRequest method entry");
                context.Complete(Response.FromException(ex));
            }
        }

        private static async Task CompleteAsync(Task<Response> invocation, IResponseCompletionSource context)
        {
            try
            {
                context.Complete(await invocation);
            }
            catch (Exception ex)
            {
                context.Complete(Response.FromException(ex));
            }
        }
        
        public void SendResponse(Message request, Response response)
        {
            throw new NotSupportedException("Client does not send responses");
        }

        public void ReceiveResponse(Message message)
        {
            throw new NotImplementedException("RPC response handling not yet implemented");
        }

        public IAddressable CreateObjectReference(IAddressable obj)
        {
            throw new NotSupportedException("Object references are not supported in RPC mode");
        }

        public void DeleteObjectReference(IAddressable obj)
        {
            // Not supported in RPC mode
        }

        public void BreakOutstandingMessagesToSilo(SiloAddress deadSilo)
        {
            // Not applicable for RPC
        }

        public int GetRunningRequestsCount(GrainInterfaceType grainInterfaceType)
        {
            // For testing purposes - always return 0
            return 0;
        }
    }
}
