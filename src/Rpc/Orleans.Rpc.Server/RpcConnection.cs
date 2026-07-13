using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.CodeGeneration;
using Orleans.Configuration;
using Granville.Rpc.Transport;
using Orleans.Runtime;
using Orleans.Runtime.Messaging;
using Orleans.Serialization;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Invocation;
using Orleans.Serialization.Session;
using Orleans.Utilities;
using Granville.Rpc.Security;
using Granville.Rpc.Security.Authorization;

namespace Granville.Rpc
{
    /// <summary>
    /// Represents a datagram-based RPC connection.
    /// Unlike Orleans' Connection class which reads from a PipeReader,
    /// this handles discrete messages received from the transport.
    /// </summary>
    internal sealed class RpcConnection : IDisposable
    {
        private readonly ILogger<RpcConnection> _logger;
        private readonly RpcCatalog _catalog;
        private readonly IPEndPoint _remoteEndPoint;
        private readonly string _connectionId;
        private readonly IRpcTransport _transport;
        private readonly CancellationTokenSource _cancellationTokenSource;
        private readonly ConcurrentDictionary<Guid, Protocol.RpcRequest> _pendingRequests = new();
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<Protocol.RpcResponse>> _pendingObserverResponses = new();
        private readonly Serializer _serializer;
        private readonly RpcSerializationSessionFactory _sessionFactory;
        private readonly IRpcAuthorizationFilter? _authorizationFilter;
        private readonly IConnectionUserAccessor? _connectionUserAccessor;
        private readonly RpcObserverRegistry _observerRegistry;
        private string? _clientId;

        private int _disposed;
        private volatile bool _observerCallbacksEnabled;

        public RpcConnection(
            string connectionId,
            IPEndPoint remoteEndPoint,
            IRpcTransport transport,
            RpcCatalog catalog,
            Serializer serializer,
            RpcSerializationSessionFactory sessionFactory,
            RpcObserverRegistry observerRegistry,
            ILogger<RpcConnection> logger,
            IRpcAuthorizationFilter? authorizationFilter = null,
            IConnectionUserAccessor? connectionUserAccessor = null)
        {
            _connectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
            _remoteEndPoint = remoteEndPoint ?? throw new ArgumentNullException(nameof(remoteEndPoint));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
            _observerRegistry = observerRegistry ?? throw new ArgumentNullException(nameof(observerRegistry));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _authorizationFilter = authorizationFilter;
            _connectionUserAccessor = connectionUserAccessor;
            _cancellationTokenSource = new CancellationTokenSource();
        }

        /// <summary>
        /// Gets the connection ID.
        /// </summary>
        public string ConnectionId => _connectionId;

        /// <summary>
        /// Gets the remote endpoint.
        /// </summary>
        public IPEndPoint RemoteEndPoint => _remoteEndPoint;

        /// <summary>
        /// Gets the validated identity from this connection's protocol-v4 handshake.
        /// </summary>
        public string? ClientId => _clientId;

        public void BindClient(string clientId)
        {
            Protocol.RpcObserverId.ValidateClientId(clientId);
            _clientId = clientId;
            _observerCallbacksEnabled = false;
        }

        public void EnableObserverCallbacks() => _observerCallbacksEnabled = true;

        /// <summary>
        /// Processes an incoming RPC request message by deserializing the Orleans generated
        /// invokable it carries, binding it to the target activation and executing it.
        /// </summary>
        public async Task ProcessRequestAsync(Protocol.RpcRequest request)
        {
            if (_disposed != 0)
            {
                _logger.LogWarning("Ignoring request on disposed connection {ConnectionId}", _connectionId);
                return;
            }

            // Get authenticated user from connection
            var user = _connectionUserAccessor?.GetUserForConnection(_connectionId);

            // Set security context for this request
            using var securityScope = RpcSecurityContext.SetContext(
                user,
                _connectionId,
                _remoteEndPoint,
                request.MessageId);

            IInvokable? invokable = null;
            try
            {
                invokable = DeserializeInvokable(request);
                // Resolved mode is used only for the success-path response; every failure
                // response (authorization denial, transport-level error) is hard-coded to
                // ReliableOrdered below so the client reliably learns about the failure.
                var deliveryMode = RpcDeliveryModeResolver.Resolve(invokable.GetMethod());

                // Authorization check, resolved from the invokable's method metadata
                if (_authorizationFilter != null)
                {
                    var authResult = await AuthorizeRequestAsync(request, invokable, user);
                    if (!authResult.IsAuthorized)
                    {
                        _logger.LogWarning(
                            "[RPC] Authorization denied for {ConnectionId}: {Reason}",
                            _connectionId, authResult.FailureReason);

                        var errorResponse = new Protocol.RpcResponse
                        {
                            RequestId = request.MessageId,
                            Success = false,
                            ErrorMessage = $"Authorization denied: {authResult.FailureReason}"
                        };
                        // Control-plane failure: always ReliableOrdered, regardless of the
                        // invoked method's own delivery mode. If the method is Unreliable and
                        // this denial were sent on the same unreliable channel, a dropped packet
                        // would leave the client unaware of the denial - it would just time out
                        // and (per the retry path) may retry into the same denial repeatedly
                        // rather than failing fast with the actual reason.
                        if (!request.IsOneWay)
                        {
                            await SendResponseAsync(errorResponse, RpcDeliveryMode.ReliableOrdered);
                        }
                        return;
                    }
                }

                // Registration is application-visible resource allocation. Perform it only
                // after authorization succeeds, and admit all observer arguments atomically so
                // a request which exceeds the per-connection cap cannot leave a partial batch.
                RegisterObserverArguments(invokable);

                // The catalog binds the invokable to the activation and executes it under the
                // per-activation turn gate; grain exceptions come back as an ExceptionResponse,
                // so grain failures propagate to the client as typed exceptions.
                var invokeResponse = await _catalog.InvokeAsync(request.GrainId, invokable);

                if (request.IsOneWay)
                {
                    invokeResponse.Dispose();
                    return;
                }

                byte[] payload;
                try
                {
                    payload = _sessionFactory.SerializeWithIsolatedSession<Response>(_serializer, invokeResponse);
                }
                finally
                {
                    invokeResponse.Dispose();
                }

                var response = new Protocol.RpcResponse
                {
                    RequestId = request.MessageId,
                    Success = true,
                    Payload = payload
                };

                await SendResponseAsync(response, deliveryMode);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing request {MessageId} for grain {GrainId}: {ErrorMessage}",
                    request.MessageId, request.GrainId, ex.Message);

                // Transport-level error: no grain Response object exists for this failure.
                // Always ReliableOrdered - see the authorization-denial path above for why
                // control-plane failures must not ride the invoked method's own delivery mode.
                var errorResponse = new Protocol.RpcResponse
                {
                    RequestId = request.MessageId,
                    Success = false,
                    ErrorMessage = ex.Message
                };

                if (!request.IsOneWay)
                {
                    await SendResponseAsync(errorResponse, RpcDeliveryMode.ReliableOrdered);
                }
            }
            finally
            {
                invokable?.Dispose();
            }
        }

        private IInvokable DeserializeInvokable(Protocol.RpcRequest request)
        {
            object? deserialized;
            try
            {
                deserialized = _sessionFactory.DeserializeWithIsolatedSession<object>(_serializer, request.InvokablePayload);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Failed to deserialize invokable payload for grain {request.GrainId}, interface {request.InterfaceType}. " +
                    "This usually indicates mismatched grain interface contracts between client and server.", ex);
            }

            if (deserialized is not IInvokable invokable)
            {
                throw new InvalidOperationException(
                    $"Request payload for grain {request.GrainId}, interface {request.InterfaceType} did not contain an invokable " +
                    $"(got {deserialized?.GetType().FullName ?? "null"}).");
            }

            return invokable;
        }

        private void RegisterObserverArguments(IInvokable invokable)
        {
            var clientId = _clientId
                ?? throw new InvalidOperationException($"Connection {_connectionId} has no validated client identity.");

            var observerIds = new List<GrainId>();

            for (var index = 0; index < invokable.GetArgumentCount(); index++)
            {
                if (invokable.GetArgument(index) is not IGrainObserver observer)
                {
                    continue;
                }

                if (observer is not GrainReference reference)
                {
                    throw new InvalidOperationException(
                        $"Observer argument {index} on {invokable.GetInterfaceName()}.{invokable.GetMethodName()} is not a grain reference.");
                }

                observerIds.Add(reference.GrainId);
            }

            if (observerIds.Count > 0)
            {
                _observerRegistry.RegisterMany(observerIds, this, clientId);
            }
        }

        /// <summary>
        /// Sends a response message to the remote endpoint using the given delivery mode.
        /// </summary>
        public async Task SendResponseAsync(Protocol.RpcResponse response, RpcDeliveryMode deliveryMode = RpcDeliveryMode.ReliableOrdered)
        {
            try
            {
                var messageSerializer = _catalog.ServiceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
                var responseData = messageSerializer.SerializeMessage(response);
                await _transport.SendToConnectionAsync(_connectionId, responseData, deliveryMode, CancellationToken.None);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("No connected peer"))
            {
                // Client has disconnected - this is expected if the client lost interest in this server
                _logger.LogDebug("Client disconnected before response could be sent for request {MessageId}", response.MessageId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send response {MessageId}", response.MessageId);
                throw;
            }
        }

        /// <summary>
        /// Sends a one-way observer invocation to this connection.
        /// </summary>
        public Task SendObserverAsync(Protocol.RpcObserverRequest request, RpcDeliveryMode deliveryMode)
        {
            if (request.ResponseExpected)
            {
                throw new ArgumentException(
                    "A response-expected observer request must use SendObserverWithResponseAsync.",
                    nameof(request));
            }

            if (_disposed != 0)
            {
                throw new ObjectDisposedException(nameof(RpcConnection));
            }

            if (!_observerCallbacksEnabled)
            {
                throw new InvalidOperationException(
                    $"Observer callbacks are not enabled on connection {_connectionId} until its handshake acknowledgment is sent.");
            }

            var serializer = _catalog.ServiceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
            var data = serializer.SerializeMessage(request);
            return _transport.SendToConnectionAsync(_connectionId, data, deliveryMode, CancellationToken.None);
        }

        /// <summary>
        /// Sends a two-way observer invocation and awaits the existing RPC response correlated
        /// by the observer request's message id.
        /// </summary>
        public async Task<Protocol.RpcResponse> SendObserverWithResponseAsync(
            Protocol.RpcObserverRequest request,
            RpcDeliveryMode deliveryMode,
            TimeSpan timeout)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (!request.ResponseExpected)
            {
                throw new ArgumentException(
                    "A two-way observer request must declare ResponseExpected.",
                    nameof(request));
            }

            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Observer response timeout must be positive.");
            }

            if (_disposed != 0)
            {
                throw new ObjectDisposedException(nameof(RpcConnection));
            }

            if (!_observerCallbacksEnabled)
            {
                throw new InvalidOperationException(
                    $"Observer callbacks are not enabled on connection {_connectionId} until its handshake acknowledgment is sent.");
            }

            var completion = new TaskCompletionSource<Protocol.RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pendingObserverResponses.TryAdd(request.MessageId, completion))
            {
                throw new InvalidOperationException($"Duplicate observer callback request id: {request.MessageId}.");
            }

            using var timeoutSource = new CancellationTokenSource(timeout);
            try
            {
                var serializer = _catalog.ServiceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
                var data = serializer.SerializeMessage(request);
                await _transport.SendToConnectionAsync(_connectionId, data, deliveryMode, CancellationToken.None)
                    .WaitAsync(timeoutSource.Token)
                    .ConfigureAwait(false);
                return await completion.Task.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested)
            {
                _pendingObserverResponses.TryRemove(request.MessageId, out _);
                throw new TimeoutException(
                    $"Awaited observer callback {request.MessageId} to client '{_clientId ?? _connectionId}' " +
                    $"timed out after {timeout.TotalMilliseconds:0}ms.");
            }
            catch
            {
                _pendingObserverResponses.TryRemove(request.MessageId, out _);
                throw;
            }
        }

        /// <summary>
        /// Completes a pending server-initiated observer callback using a client response.
        /// </summary>
        public void HandleObserverResponse(Protocol.RpcResponse response)
        {
            if (_pendingObserverResponses.TryRemove(response.RequestId, out var completion))
            {
                completion.TrySetResult(response);
            }
            else
            {
                _logger.LogDebug(
                    "Received observer response for unknown or expired callback {RequestId} on {ConnectionId}",
                    response.RequestId,
                    _connectionId);
            }
        }

        /// <summary>
        /// Authorizes an RPC request using the configured authorization filter, resolving
        /// the method and interface from the invokable's metadata. No activation is created
        /// for authorization.
        /// </summary>
        private async Task<AuthorizationResult> AuthorizeRequestAsync(
            Protocol.RpcRequest request,
            IInvokable invokable,
            RpcUserIdentity? user)
        {
            var method = invokable.GetMethod();
            var interfaceType = invokable.GetInterfaceType();

            // An IAsyncEnumerable stream start arrives as
            // IAsyncEnumerableGrainExtension.StartEnumeration with the streamed method's own
            // generated invokable as an argument. Authorize against that method — the
            // extension indirection carries no app attributes, so authorizing it instead
            // would let streams bypass [Authorize]/[RequireRole] on the streamed method.
            // MoveNext/DisposeAsync polls carry only the caller-minted 128-bit request id and
            // are covered by the start-time decision.
            if (interfaceType == typeof(IAsyncEnumerableGrainExtension)
                && TryGetInnerStreamRequest(invokable, out var streamRequest))
            {
                method = streamRequest.GetMethod();
                interfaceType = streamRequest.GetInterfaceType();
            }
            else if (interfaceType == typeof(IAsyncEnumerableGrainExtension)
                && method?.Name is nameof(IAsyncEnumerableGrainExtension.MoveNext)
                    or nameof(IAsyncEnumerableGrainExtension.DisposeAsync))
            {
                // StartEnumeration was authorized against the application method above.
                // Continuations carry only that stream's caller-minted 128-bit request id;
                // re-running an application whitelist against this framework extension would
                // reject an otherwise authorized stream and, for DisposeAsync, leak it until
                // orphan expiry. Unknown ids are rejected by the extension as missing.
                return AuthorizationResult.Success();
            }

            if (method == null || interfaceType == null)
            {
                return AuthorizationResult.Fail(
                    $"Unable to resolve method metadata from invokable {invokable.GetType().FullName} for authorization");
            }

            var context = new RpcAuthorizationContext
            {
                GrainInterface = interfaceType,
                Method = method,
                GrainId = request.GrainId,
                User = user,
                RemoteEndpoint = _remoteEndPoint,
                ConnectionId = _connectionId,
                RequestId = request.MessageId
            };

            return await _authorizationFilter!.AuthorizeAsync(context);
        }

        private static bool TryGetInnerStreamRequest(IInvokable invokable, [NotNullWhen(true)] out IInvokable? inner)
        {
            for (var i = 0; i < invokable.GetArgumentCount(); i++)
            {
                if (invokable.GetArgument(i) is IInvokable nested)
                {
                    inner = nested;
                    return true;
                }
            }

            inner = null;
            return false;
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0)
            {
                var connectionLost = new InvalidOperationException(
                    $"Awaited observer callbacks to client '{_clientId ?? _connectionId}' cannot complete because its connection closed.");
                foreach (var pending in _pendingObserverResponses)
                {
                    if (_pendingObserverResponses.TryRemove(pending.Key, out var completion))
                    {
                        completion.TrySetException(connectionLost);
                    }
                }
                _cancellationTokenSource?.Cancel();
                _cancellationTokenSource?.Dispose();
                _observerRegistry.RemoveConnection(this);
            }
        }
    }

}
