using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
        private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeAsyncEnumerables = new();
        private readonly InterfaceToImplementationMappingCache _interfaceToImplementationMapping;
        private readonly Serializer _serializer;
        private readonly RpcSerializationSessionFactory _sessionFactory;
        private readonly IRpcAuthorizationFilter? _authorizationFilter;
        private readonly IConnectionUserAccessor? _connectionUserAccessor;

        private int _disposed;

        public RpcConnection(
            string connectionId,
            IPEndPoint remoteEndPoint,
            IRpcTransport transport,
            RpcCatalog catalog,
            InterfaceToImplementationMappingCache interfaceToImplementationMapping,
            Serializer serializer,
            RpcSerializationSessionFactory sessionFactory,
            ILogger<RpcConnection> logger,
            IRpcAuthorizationFilter? authorizationFilter = null,
            IConnectionUserAccessor? connectionUserAccessor = null)
        {
            _connectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
            _remoteEndPoint = remoteEndPoint ?? throw new ArgumentNullException(nameof(remoteEndPoint));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _interfaceToImplementationMapping = interfaceToImplementationMapping ?? throw new ArgumentNullException(nameof(interfaceToImplementationMapping));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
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
            // Transport-level failures (payload deserialization, authorization denial) have no
            // resolved method to derive a delivery mode from; they default to ReliableOrdered so
            // the client reliably learns about the failure.
            var deliveryMode = RpcDeliveryMode.ReliableOrdered;
            try
            {
                invokable = DeserializeInvokable(request);
                deliveryMode = RpcDeliveryModeResolver.Resolve(invokable.GetMethod());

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
                        await SendResponseAsync(errorResponse, RpcDeliveryMode.ReliableOrdered);
                        return;
                    }
                }

                var grainContext = await _catalog.GetOrCreateActivationAsync(request.GrainId);
                if (grainContext == null)
                {
                    throw new InvalidOperationException($"Grain context not found for {request.GrainId}");
                }

                invokable.SetTarget(grainContext);

                // Generated invokables catch grain exceptions and return an ExceptionResponse,
                // so grain failures propagate to the client as typed exceptions.
                Response invokeResponse;
                try
                {
                    invokeResponse = await invokable.Invoke();
                }
                catch (Exception ex)
                {
                    invokeResponse = Response.FromException(ex);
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

                await SendResponseAsync(errorResponse, RpcDeliveryMode.ReliableOrdered);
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

        private byte[] SerializeResult(object result)
        {
            if (result == null)
            {
                _logger.LogDebug("[RPC_SERVER] SerializeResult: result is null, returning empty array");
                return Array.Empty<byte>();
            }

            var resultType = result.GetType();
            _logger.LogDebug("[RPC_SERVER] SerializeResult: attempting to serialize type {ResultType}", resultType.FullName);

            // Debug logging for VoidTaskResult issue
            if (resultType.FullName == "System.Threading.Tasks.VoidTaskResult")
            {
                _logger.LogError("CRITICAL: Attempting to serialize VoidTaskResult! This should have been caught earlier. " +
                    "Result type: {ResultType}, Result value: {ResultValue}. Stack trace: {StackTrace}", 
                    resultType.FullName, result?.ToString() ?? "null", Environment.StackTrace);
                // Return empty array instead of throwing
                return Array.Empty<byte>();
            }

            try
            {
                // Use Orleans binary serialization with isolated session
                using var session = _sessionFactory.CreateSession();
                var writer = new ArrayBufferWriter<byte>();
                _serializer.Serialize(result, writer, session);
                var serializedBytes = writer.WrittenMemory.ToArray();
                
                _logger.LogDebug("[RPC_SERVER] Successfully serialized {ResultType} to {ByteCount} bytes with isolated session", 
                    resultType.FullName, serializedBytes.Length);
                
                // Add Orleans binary marker byte (0x00) to match client expectations
                var finalResult = new byte[serializedBytes.Length + 1];
                finalResult[0] = 0x00; // Orleans binary marker
                Array.Copy(serializedBytes, 0, finalResult, 1, serializedBytes.Length);
                
                _logger.LogDebug("[RPC_SERVER] Added Orleans binary marker, final size: {ByteCount} bytes", finalResult.Length);
                
                return finalResult;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[RPC_SERVER] Failed to serialize result of type {ResultType}: {Error}", 
                    resultType.FullName, ex.Message);
                throw;
            }
        }

        /// <summary>
        /// Processes an IAsyncEnumerable request and starts sending results back to the client.
        /// </summary>
        public async Task ProcessAsyncEnumerableRequestAsync(Protocol.RpcAsyncEnumerableRequest request)
        {
            if (_disposed != 0)
            {
                _logger.LogWarning("Ignoring async enumerable request on disposed connection {ConnectionId}", _connectionId);
                return;
            }

            var asyncEnumerableCts = new CancellationTokenSource();
            
            try
            {
                // Store the cancellation token source for this stream
                if (!_activeAsyncEnumerables.TryAdd(request.StreamId, asyncEnumerableCts))
                {
                    _logger.LogWarning("Duplicate stream ID: {StreamId}", request.StreamId);
                    return;
                }
                
                // Start async enumeration in background
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await StreamAsyncEnumerableMethodAsync(request, asyncEnumerableCts.Token);
                    }
                    finally
                    {
                        _activeAsyncEnumerables.TryRemove(request.StreamId, out _);
                    }
                }, asyncEnumerableCts.Token);

                // Send initial response to acknowledge async enumeration started
                var response = new Protocol.RpcResponse
                {
                    RequestId = request.MessageId,
                    Success = true
                };
                await SendResponseAsync(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process async enumerable request {StreamId}", request.StreamId);
                
                // Send error item
                var errorItem = new Protocol.RpcAsyncEnumerableItem
                {
                    StreamId = request.StreamId,
                    SequenceNumber = 0,
                    IsComplete = true,
                    ErrorMessage = ex.Message
                };
                await SendAsyncEnumerableItemAsync(errorItem);
            }
        }
        
        /// <summary>
        /// Cancels an active IAsyncEnumerable stream.
        /// </summary>
        public async Task CancelAsyncEnumerableAsync(Guid streamId)
        {
            if (_activeAsyncEnumerables.TryRemove(streamId, out var cts))
            {
                cts?.Cancel();
                cts?.Dispose();
                _logger.LogDebug("Cancelled stream {StreamId}", streamId);
                
                // Send completion item
                var completeItem = new Protocol.RpcAsyncEnumerableItem
                {
                    StreamId = streamId,
                    SequenceNumber = -1,
                    IsComplete = true
                };
                await SendAsyncEnumerableItemAsync(completeItem);
            }
        }
        
        private async Task StreamAsyncEnumerableMethodAsync(Protocol.RpcAsyncEnumerableRequest request, CancellationToken cancellationToken)
        {
            try
            {
                // Get or create the grain activation
                _logger.LogDebug("[RPC_SERVER] Getting grain activation for streaming GrainId: {GrainId}", request.GrainId);
                var grainContext = await _catalog.GetOrCreateActivationAsync(request.GrainId);

                if (grainContext == null)
                {
                    _logger.LogError("[RPC_SERVER] GrainContext is null for streaming GrainId: {GrainId}", request.GrainId);
                    throw new InvalidOperationException($"Grain context not found for {request.GrainId}");
                }

                _logger.LogDebug("[RPC_SERVER] Got grain context for streaming, getting grain instance");
                var grain = grainContext.GrainInstance;

                if (grain == null)
                {
                    _logger.LogError("[RPC_SERVER] Grain instance is null for streaming GrainId: {GrainId}, GrainContext type: {ContextType}", 
                        request.GrainId, grainContext.GetType().Name);
                    throw new InvalidOperationException($"Grain instance not found for {request.GrainId}");
                }

                _logger.LogDebug("[RPC_SERVER] Successfully retrieved grain instance for streaming, type: {GrainType}", grain.GetType().Name);

                // Find the method to invoke
                var grainType = grain.GetType();
                Type interfaceType = null;
                
                foreach (var iface in grainType.GetInterfaces())
                {
                    if (!iface.IsClass &&
                        typeof(IGrain).IsAssignableFrom(iface) &&
                        iface != typeof(IGrainObserver) &&
                        iface != typeof(IAddressable) &&
                        iface != typeof(IGrainExtension) &&
                        iface != typeof(IGrain) &&
                        iface != typeof(IGrainWithGuidKey) &&
                        iface != typeof(IGrainWithIntegerKey) &&
                        iface != typeof(IGrainWithGuidCompoundKey) &&
                        iface != typeof(IGrainWithIntegerCompoundKey) &&
                        iface != typeof(ISystemTarget))
                    {
                        interfaceType = iface;
                        break;
                    }
                }

                if (interfaceType == null)
                {
                    throw new InvalidOperationException($"No grain interface found on type {grainType.Name}");
                }

                // Get methods sorted alphabetically
                var methods = interfaceType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => !m.IsSpecialName)
                    .OrderBy(m => m.Name, StringComparer.Ordinal)
                    .ToArray();

                if (request.MethodId >= methods.Length)
                {
                    throw new InvalidOperationException($"Method ID {request.MethodId} not found on interface {interfaceType.Name}");
                }

                var method = methods[request.MethodId];
                
                // Verify the method returns IAsyncEnumerable<T>
                if (!method.ReturnType.IsGenericType ||
                    method.ReturnType.GetGenericTypeDefinition() != typeof(IAsyncEnumerable<>))
                {
                    throw new InvalidOperationException($"Method {method.Name} does not return IAsyncEnumerable");
                }

                // Deserialize arguments
                object[] arguments = null;
                var parameters = method.GetParameters();

                if (request.Arguments != null && request.Arguments.Length > 0)
                {
                    // Use Orleans binary deserialization
                    var deserializedArgs = _serializer.Deserialize<object[]>(request.Arguments);
                    
                    arguments = new object[parameters.Length];
                    
                    for (int i = 0; i < Math.Min(deserializedArgs?.Length ?? 0, parameters.Length); i++)
                    {
                        var paramType = parameters[i].ParameterType;
                        if (paramType == typeof(CancellationToken))
                        {
                            arguments[i] = cancellationToken;
                        }
                        else
                        {
                            arguments[i] = deserializedArgs[i];
                        }
                    }
                }
                else
                {
                    arguments = new object[parameters.Length];
                    // Check if last parameter is CancellationToken
                    if (parameters.Length > 0 && parameters[^1].ParameterType == typeof(CancellationToken))
                    {
                        arguments[^1] = cancellationToken;
                    }
                }

                // Find the implementation method
                var implementationMap = _interfaceToImplementationMapping.GetOrCreate(grainType, interfaceType);
                if (!implementationMap.TryGetValue(method, out var methodEntry))
                {
                    throw new InvalidOperationException($"Implementation not found for method {method.Name}");
                }

                // Invoke the method
                var result = methodEntry.ImplementationMethod.Invoke(grain, arguments);
                
                // Get the IAsyncEnumerable<T>
                var itemType = method.ReturnType.GetGenericArguments()[0];
                var enumerableType = typeof(IAsyncEnumerable<>).MakeGenericType(itemType);
                
                // Use reflection to iterate the async enumerable
                var getAsyncEnumeratorMethod = enumerableType.GetMethod("GetAsyncEnumerator");
                var asyncEnumerator = getAsyncEnumeratorMethod.Invoke(result, new object[] { cancellationToken });
                var moveNextAsyncMethod = asyncEnumerator.GetType().GetMethod("MoveNextAsync");
                var currentProperty = asyncEnumerator.GetType().GetProperty("Current");
                
                long sequenceNumber = 0;
                
                while (!cancellationToken.IsCancellationRequested)
                {
                    var moveNextTask = (ValueTask<bool>)moveNextAsyncMethod.Invoke(asyncEnumerator, null);
                    var hasNext = await moveNextTask;
                    
                    if (!hasNext)
                        break;
                    
                    var current = currentProperty.GetValue(asyncEnumerator);
                    
                    // Serialize and send the item
                    var item = new Protocol.RpcAsyncEnumerableItem
                    {
                        StreamId = request.StreamId,
                        SequenceNumber = sequenceNumber++,
                        ItemData = SerializeResult(current),
                        IsComplete = false
                    };
                    
                    await SendAsyncEnumerableItemAsync(item);
                }
                
                // Send completion item
                var completeItem = new Protocol.RpcAsyncEnumerableItem
                {
                    StreamId = request.StreamId,
                    SequenceNumber = sequenceNumber,
                    IsComplete = true
                };
                
                await SendAsyncEnumerableItemAsync(completeItem);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error enumerating from grain method");
                
                // Send error item
                var errorItem = new Protocol.RpcAsyncEnumerableItem
                {
                    StreamId = request.StreamId,
                    SequenceNumber = -1,
                    IsComplete = true,
                    ErrorMessage = ex.Message
                };
                
                await SendAsyncEnumerableItemAsync(errorItem);
            }
        }
        
        private async Task SendAsyncEnumerableItemAsync(Protocol.RpcAsyncEnumerableItem item)
        {
            var messageSerializer = _catalog.ServiceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
            var messageData = messageSerializer.SerializeMessage(item);
            
            // Use SendToConnectionAsync when we have a connection ID
            if (!string.IsNullOrEmpty(_connectionId))
            {
                await _transport.SendToConnectionAsync(_connectionId, messageData, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
            }
            else
            {
                await _transport.SendAsync(_remoteEndPoint, messageData, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
            }
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) == 0)
            {
                // Cancel all active async enumerable operations
                foreach (var kvp in _activeAsyncEnumerables)
                {
                    kvp.Value?.Cancel();
                    kvp.Value?.Dispose();
                }
                _activeAsyncEnumerables.Clear();
                
                _cancellationTokenSource?.Cancel();
                _cancellationTokenSource?.Dispose();
            }
        }
    }

}
