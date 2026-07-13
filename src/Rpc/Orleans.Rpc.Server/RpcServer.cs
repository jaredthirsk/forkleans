using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration;
using Granville.Rpc.Configuration;
using Granville.Rpc.Telemetry;
using Granville.Rpc.Transport;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Serialization.Session;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Invocation;
using Orleans.Metadata;
using Granville.Rpc.Security;
using Granville.Rpc.Security.Authorization;

namespace Granville.Rpc
{
    /// <summary>
    /// Main RPC server implementation.
    /// </summary>
    internal sealed class RpcServer : ILifecycleParticipant<IRpcServerLifecycle>
    {
        private readonly ILogger<RpcServer> _logger;
        private readonly ILocalRpcServerDetails _serverDetails;
        private readonly RpcServerOptions _options;
        private readonly IRpcTransportFactory _transportFactory;
        private readonly IRpcServerLifecycle _lifecycle;
        private readonly RpcCatalog _catalog;
        private readonly Orleans.Serialization.Serializer _serializer;
        private readonly ILoggerFactory _loggerFactory;
        private readonly IClusterManifestProvider _manifestProvider;
        private readonly GrainInterfaceTypeToGrainTypeResolver _interfaceToGrainResolver;
        private readonly RpcObserverRegistry _observerRegistry;
        private readonly IServiceProvider _serviceProvider;
        
        private IRpcTransport _transport;
        private readonly ConcurrentDictionary<string, RpcConnection> _connections = new();
        private readonly ConcurrentDictionary<string, int> _completedHandshakes = new();

        public RpcServer(
            ILogger<RpcServer> logger,
            ILocalRpcServerDetails serverDetails,
            IOptions<RpcServerOptions> options,
            IRpcTransportFactory transportFactory,
            IRpcServerLifecycle lifecycle,
            RpcCatalog catalog,
            Orleans.Serialization.Serializer serializer,
            ILoggerFactory loggerFactory,
            IClusterManifestProvider manifestProvider,
            GrainInterfaceTypeToGrainTypeResolver interfaceToGrainResolver,
            RpcObserverRegistry observerRegistry,
            IServiceProvider serviceProvider)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _serverDetails = serverDetails ?? throw new ArgumentNullException(nameof(serverDetails));
            _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
            _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
            _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            _manifestProvider = manifestProvider ?? throw new ArgumentNullException(nameof(manifestProvider));
            _interfaceToGrainResolver = interfaceToGrainResolver ?? throw new ArgumentNullException(nameof(interfaceToGrainResolver));
            _observerRegistry = observerRegistry ?? throw new ArgumentNullException(nameof(observerRegistry));
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            
            _logger.LogInformation("RpcServer created, registering with lifecycle");
        }

        public void Participate(IRpcServerLifecycle lifecycle)
        {
            lifecycle.Subscribe<RpcServer>(
                RpcServerLifecycleStage.TransportInit,
                OnTransportInit,
                OnTransportStop);

            lifecycle.Subscribe<RpcServer>(
                RpcServerLifecycleStage.TransportStart,
                OnTransportStart,
                _ => Task.CompletedTask);
        }

        private Task OnTransportInit(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Initializing RPC transport for server {ServerName}", _serverDetails.ServerName);
            
            _transport = _transportFactory.CreateTransport(_catalog.ServiceProvider);
            _transport.DataReceived += OnDataReceived;
            _transport.ConnectionEstablished += OnConnectionEstablished;
            _transport.ConnectionClosed += OnConnectionClosed;

            return Task.CompletedTask;
        }

        private async Task OnTransportStart(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting RPC transport on {Endpoint}", _serverDetails.ServerEndpoint);
            
            await _transport.StartAsync(_serverDetails.ServerEndpoint, cancellationToken);
            
            _logger.LogInformation("RPC server {ServerName} is listening on {Endpoint}", 
                _serverDetails.ServerName, _serverDetails.ServerEndpoint);
        }

        private async Task OnTransportStop(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Stopping RPC transport");
            
            if (_transport != null)
            {
                _transport.DataReceived -= OnDataReceived;
                _transport.ConnectionEstablished -= OnConnectionEstablished;
                _transport.ConnectionClosed -= OnConnectionClosed;
                
                await _transport.StopAsync(cancellationToken);
                _transport.Dispose();
                _transport = null;
            }
            
            // Clean up all connections
            foreach (var kvp in _connections)
            {
                kvp.Value.Dispose();
            }
            _connections.Clear();
            _logger.LogDebug("Cleaned up all RPC connections");
        }

        private async void OnDataReceived(object sender, RpcDataReceivedEventArgs e)
        {
            try
            {
                _logger.LogDebug("RPC Server OnDataReceived: Received {ByteCount} bytes from {Endpoint}, ConnectionId: {ConnectionId}", 
                    e.Data.Length, e.RemoteEndPoint, e.ConnectionId);
                
                // Record message size metric
                RpcServerTelemetry.MessageSize.Record(e.Data.Length, new KeyValuePair<string, object?>("direction", "inbound"));
                
                // Deserialize the message
                var messageSerializer = _catalog.ServiceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
                var message = messageSerializer.DeserializeMessage(e.Data);
                
                _logger.LogDebug("RPC Server OnDataReceived: Deserialized message of type {MessageType} from {Endpoint}", 
                    message?.GetType().Name ?? "null", e.RemoteEndPoint);

                // Handle different message types
                switch (message)
                {
                    case Protocol.RpcHandshake handshake:
                        await HandleHandshake(handshake, e.RemoteEndPoint, e.ConnectionId);
                        break;
                        
                    case Protocol.RpcRequest request:
                        _logger.LogDebug("RPC Server OnDataReceived: Received RPC request {MessageId} for grain {GrainId}, interface {InterfaceType}",
                            request.MessageId, request.GrainId, request.InterfaceType);
                        RpcServerTelemetry.RequestsReceived.Add(1,
                            new KeyValuePair<string, object?>("grain.id", request.GrainId.ToString()),
                            new KeyValuePair<string, object?>("interface.type", request.InterfaceType.ToString()));
                        await HandleRequest(request, e.RemoteEndPoint, e.ConnectionId);
                        break;

                    case Protocol.RpcResponse response:
                        HandleObserverResponse(response, e.RemoteEndPoint, e.ConnectionId);
                        break;

                    case Protocol.RpcObserverRegistration registration:
                        HandleObserverRegistration(registration, e.RemoteEndPoint, e.ConnectionId);
                        break;

                    case Protocol.RpcObserverRejection rejection:
                        HandleObserverRejection(rejection, e.RemoteEndPoint, e.ConnectionId);
                        break;
                        
                    case Protocol.RpcHeartbeat heartbeat:
                        await HandleHeartbeat(heartbeat, e.RemoteEndPoint, e.ConnectionId);
                        break;
                        
                    default:
                        _logger.LogWarning("Received unexpected message type: {Type}", message.GetType().Name);
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing received data from {Endpoint}", e.RemoteEndPoint);
                RpcServerTelemetry.TransportErrors.Add(1, 
                    new KeyValuePair<string, object?>("error.type", ex.GetType().Name),
                    new KeyValuePair<string, object?>("remote.endpoint", e.RemoteEndPoint.ToString()));
            }
        }

        private async Task HandleHandshake(Protocol.RpcHandshake handshake, IPEndPoint remoteEndpoint, string connectionId)
        {
            using var activity = RpcServerTelemetry.StartActivityIfEnabled(RpcServerTelemetry.HandshakeActivity);
            activity?.SetTag("client.id", handshake.ClientId);
            activity?.SetTag("protocol.version", handshake.ProtocolVersion);
            activity?.SetTag("remote.endpoint", remoteEndpoint.ToString());
            
            var stopwatch = Stopwatch.StartNew();
            
            _logger.LogInformation("Received handshake from client {ClientId}, protocol version {Version}",
                handshake.ClientId, handshake.ProtocolVersion);

            var connectionKey = connectionId ?? remoteEndpoint.ToString();

            try
            {

            if (handshake.ProtocolVersion != Protocol.RpcProtocolVersion.Current)
            {
                // Reply with our version so a newer client can fail loudly; requests from this
                // connection are refused until a matching-version handshake completes.
                _logger.LogError(
                    "Rejecting handshake from client {ClientId}: protocol version {Version} does not match expected {Expected}",
                    handshake.ClientId, handshake.ProtocolVersion, Protocol.RpcProtocolVersion.Current);
                _completedHandshakes.TryRemove(connectionKey, out _);
            }

            // Build grain manifest for the client. This can throw (contract-hash publication
            // fails closed on an un-hashable interface) — it must run before the connection
            // is marked handshake-complete, or a failed handshake would leave the connection
            // admitted by HandleRequest's pre-handshake guard.
            var manifest = BuildGrainManifest();

            if (handshake.ProtocolVersion == Protocol.RpcProtocolVersion.Current)
            {
                var connection = GetOrCreateConnection(connectionKey, remoteEndpoint);
                connection.BindClient(handshake.ClientId);
                _observerRegistry.ReplaceSnapshot(connection, handshake.ClientId, handshake.ObserverIds ?? Array.Empty<GrainId>());
                _completedHandshakes[connectionKey] = handshake.ProtocolVersion;
            }

            // Send handshake acknowledgment with manifest
            var response = new Protocol.RpcHandshakeAck
            {
                ServerId = _serverDetails.ServerId,
                ProtocolVersion = Protocol.RpcProtocolVersion.Current,
                GrainManifest = manifest
            };

            // Zone assignment is entirely delegated to the host application via IZoneAwareRpcServer.
            // The framework has no knowledge of any particular app's zone/world model.
            var zoneAwareServer = _serviceProvider.GetService<IZoneAwareRpcServer>();
            if (zoneAwareServer != null)
            {
                var zoneId = zoneAwareServer.GetZoneId();
                if (zoneId.HasValue)
                {
                    response.ZoneId = zoneId.Value;
                    _logger.LogInformation("Server is zone-aware (via IZoneAwareRpcServer), assigned to ZoneId: {ZoneId}", zoneId.Value);
                }
            }

            var messageSerializer = _catalog.ServiceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
            var responseData = messageSerializer.SerializeMessage(response);
            _logger.LogInformation("Sending handshake acknowledgment to {Endpoint} (ConnectionId: {ConnectionId}) with {GrainCount} grains in manifest, ZoneId: {ZoneId}", 
                remoteEndpoint, connectionId, manifest.GrainProperties.Count, response.ZoneId);
            
            // Use SendToConnectionAsync when we have a connection ID
            if (!string.IsNullOrEmpty(connectionId))
            {
                await _transport.SendToConnectionAsync(connectionId, responseData, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
            }
            else
            {
                await _transport.SendAsync(remoteEndpoint, responseData, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
            }

            if (handshake.ProtocolVersion == Protocol.RpcProtocolVersion.Current
                && _connections.TryGetValue(connectionKey, out var handshakenConnection))
            {
                handshakenConnection.EnableObserverCallbacks();
            }

            stopwatch.Stop();
            RpcServerTelemetry.RecordHandshake(true, stopwatch.Elapsed.TotalMilliseconds, handshake.ClientId);
            
            // Zone ID will be available via the observable gauge when implemented
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                // A connection whose handshake failed mid-processing (including a failed ack
                // send) must stay refused by the pre-handshake request guard.
                _completedHandshakes.TryRemove(connectionKey, out _);
                if (_connections.TryGetValue(connectionKey, out var failedConnection))
                {
                    _observerRegistry.RemoveConnection(failedConnection);
                }
                _logger.LogError(ex, "Error handling handshake from client {ClientId}", handshake.ClientId);
                RpcServerTelemetry.RecordHandshake(false, stopwatch.Elapsed.TotalMilliseconds, handshake.ClientId, ex.GetType().Name);
                throw;
            }
        }

        private Protocol.RpcGrainManifest BuildGrainManifest()
        {
            var manifest = new Protocol.RpcGrainManifest();
            var currentManifest = _manifestProvider.Current;

            // Build interface to grain type mappings
            foreach (var grainManifest in currentManifest.AllGrainManifests)
            {
                foreach (var grain in grainManifest.Grains)
                {
                    // Extract interfaces implemented by this grain
                    var grainProperties = grain.Value.Properties;
                    foreach (var prop in grainProperties)
                    {
                        if (prop.Key.StartsWith("interface.") && prop.Key != "interface.count")
                        {
                            var interfaceType = prop.Value;
                            manifest.InterfaceToGrainMappings[interfaceType] = grain.Key.ToString();
                        }
                    }
                    
                    // Store grain properties
                    manifest.GrainProperties[grain.Key.ToString()] = new Dictionary<string, string>(grain.Value.Properties);
                }

                // Store interface properties
                foreach (var iface in grainManifest.Interfaces)
                {
                    manifest.InterfaceProperties[iface.Key.ToString()] = new Dictionary<string, string>(iface.Value.Properties);
                }
            }

            // Publish a deterministic contract hash per interface so clients can detect
            // contract skew at handshake time instead of failing mid-call. Fails closed: an
            // interface we cannot hash would otherwise be silently exempt from validation on
            // every client (an unpublished entry is indistinguishable from "not shared").
            var grainTypeOptions = _serviceProvider.GetRequiredService<IOptions<GrainTypeOptions>>().Value;
            var interfaceTypeResolver = _serviceProvider.GetRequiredService<GrainInterfaceTypeResolver>();
            foreach (var interfaceType in grainTypeOptions.Interfaces)
            {
                try
                {
                    var interfaceTypeId = interfaceTypeResolver.GetGrainInterfaceType(interfaceType);
                    manifest.InterfaceContractHashes[interfaceTypeId.ToString()] =
                        Protocol.RpcInterfaceContractHasher.ComputeHash(interfaceType);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Cannot publish a contract hash for grain interface '{interfaceType.FullName}'. " +
                        "Refusing to complete the handshake with a partial contract manifest.",
                        ex);
                }
            }

            _logger.LogDebug("Built grain manifest with {GrainCount} grains, {InterfaceCount} interfaces and {HashCount} contract hashes",
                manifest.GrainProperties.Count, manifest.InterfaceProperties.Count, manifest.InterfaceContractHashes.Count);

            return manifest;
        }

        private async Task HandleRequest(Protocol.RpcRequest request, IPEndPoint remoteEndpoint, string actualConnectionId = null)
        {
            using var activity = RpcServerTelemetry.StartActivityIfEnabled(RpcServerTelemetry.RequestActivity);
            activity?.SetTag("request.id", request.MessageId.ToString());
            activity?.SetTag("grain.id", request.GrainId.ToString());
            activity?.SetTag("interface.type", request.InterfaceType.ToString());
            activity?.SetTag("remote.endpoint", remoteEndpoint.ToString());

            var stopwatch = Stopwatch.StartNew();
            var grainType = request.GrainId.Type.ToString() ?? "unknown";

            _logger.LogDebug("RPC Server HandleRequest: Processing request {MessageId} for grain {GrainId} from {Endpoint}, ConnectionId: {ConnectionId}",
                request.MessageId, request.GrainId, remoteEndpoint, actualConnectionId);

            RpcServerTelemetry.PendingRequests.Add(1);

            try
            {
                // Use the actual connection ID if provided (from transport), otherwise use endpoint
                var connectionId = actualConnectionId ?? remoteEndpoint.ToString();

                // Refuse requests from connections that have not completed a current-version handshake
                if (!_completedHandshakes.ContainsKey(connectionId))
                {
                    _logger.LogWarning(
                        "Refusing request {MessageId} from {ConnectionId}: no protocol version {Version} handshake completed on this connection",
                        request.MessageId, connectionId, Protocol.RpcProtocolVersion.Current);

                    var connectionForError = GetOrCreateConnection(connectionId, remoteEndpoint);
                    await connectionForError.SendResponseAsync(new Protocol.RpcResponse
                    {
                        RequestId = request.MessageId,
                        Success = false,
                        ErrorMessage = $"Handshake required: this server speaks RPC protocol version {Protocol.RpcProtocolVersion.Current} " +
                                       "and no compatible handshake has completed on this connection."
                    });
                    return;
                }

                var connection = GetOrCreateConnection(connectionId, remoteEndpoint);

                // Process the request through the connection
                await connection.ProcessRequestAsync(request);

                stopwatch.Stop();
                RpcServerTelemetry.RecordRequest(grainType, "invokable", stopwatch.Elapsed.TotalMilliseconds, true);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger.LogError(ex, "Error handling request {MessageId}", request.MessageId);
                RpcServerTelemetry.RecordRequest(grainType, "invokable", stopwatch.Elapsed.TotalMilliseconds, false, ex.GetType().Name);
                throw;
            }
            finally
            {
                RpcServerTelemetry.PendingRequests.Add(-1);
            }
        }

        private RpcConnection GetOrCreateConnection(string connectionId, IPEndPoint remoteEndpoint)
        {
            return _connections.GetOrAdd(connectionId, id =>
            {
                _logger.LogDebug("Creating new RPC connection for {ConnectionId}", id);

                var connectionLogger = _loggerFactory.CreateLogger<RpcConnection>();
                var sessionFactory = _serviceProvider.GetRequiredService<RpcSerializationSessionFactory>();

                // Get optional authorization filter and user accessor from DI
                var authorizationFilter = _serviceProvider.GetService<IRpcAuthorizationFilter>();
                var connectionUserAccessor = _transport as IConnectionUserAccessor
                    ?? _serviceProvider.GetService<IConnectionUserAccessor>();

                return new RpcConnection(
                    id,
                    remoteEndpoint,
                    _transport,
                    _catalog,
                    _serializer,
                    sessionFactory,
                    _observerRegistry,
                    connectionLogger,
                    authorizationFilter,
                    connectionUserAccessor);
            });
        }

        private async Task HandleHeartbeat(Protocol.RpcHeartbeat heartbeat, IPEndPoint remoteEndpoint, string connectionId)
        {
            _logger.LogDebug("Received heartbeat from {SourceId}", heartbeat.SourceId);
            
            // Echo heartbeat back
            var response = new Protocol.RpcHeartbeat
            {
                SourceId = _serverDetails.ServerId
            };

            var messageSerializer = _catalog.ServiceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
            var responseData = messageSerializer.SerializeMessage(response);
            
            // Use SendToConnectionAsync when we have a connection ID
            if (!string.IsNullOrEmpty(connectionId))
            {
                await _transport.SendToConnectionAsync(connectionId, responseData, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
            }
            else
            {
                await _transport.SendAsync(remoteEndpoint, responseData, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
            }
        }

        private void HandleObserverRegistration(
            Protocol.RpcObserverRegistration registration,
            IPEndPoint remoteEndpoint,
            string connectionId)
        {
            var key = connectionId ?? remoteEndpoint.ToString();
            if (!_completedHandshakes.ContainsKey(key)
                || !_connections.TryGetValue(key, out var connection)
                || connection.ClientId is null)
            {
                _logger.LogError(
                    "Rejecting observer registration control {MessageId} from {ConnectionId}: no protocol-v4 handshake is complete",
                    registration.MessageId,
                    key);
                return;
            }

            foreach (var observerId in registration.ObserverIds ?? Array.Empty<GrainId>())
            {
                if (!registration.Remove)
                {
                    _logger.LogError(
                        "Rejecting observer add control for {ObserverId}: registrations are admitted only from handshake snapshots or authorized request arguments",
                        observerId);
                    continue;
                }

                if (!Protocol.RpcObserverId.IsOwnedBy(observerId, connection.ClientId))
                {
                    _logger.LogError(
                        "Rejecting observer deregistration for {ObserverId}: it is not owned by handshaken client {ClientId}",
                        observerId,
                        connection.ClientId);
                    continue;
                }

                _observerRegistry.Remove(observerId, connection);
            }
        }

        private void HandleObserverResponse(
            Protocol.RpcResponse response,
            IPEndPoint remoteEndpoint,
            string connectionId)
        {
            var key = connectionId ?? remoteEndpoint.ToString();
            if (!_completedHandshakes.ContainsKey(key) || !_connections.TryGetValue(key, out var connection))
            {
                _logger.LogError(
                    "Ignoring observer response {RequestId} from non-handshaken connection {ConnectionId}",
                    response.RequestId,
                    key);
                return;
            }

            connection.HandleObserverResponse(response);
        }

        private void HandleObserverRejection(
            Protocol.RpcObserverRejection rejection,
            IPEndPoint remoteEndpoint,
            string connectionId)
        {
            var key = connectionId ?? remoteEndpoint.ToString();
            if (!_completedHandshakes.ContainsKey(key) || !_connections.TryGetValue(key, out var connection))
            {
                _logger.LogError(
                    "Ignoring observer rejection {MessageId} from non-handshaken connection {ConnectionId}",
                    rejection.MessageId,
                    key);
                return;
            }

            _logger.LogError(
                "Client {ClientId} rejected observer callback for {ObserverId} ({Kind}): {Reason}",
                connection.ClientId,
                rejection.ObserverId,
                rejection.Kind,
                rejection.Reason);
            if (rejection.Kind is Protocol.RpcObserverRejectionKind.UnknownTarget
                or Protocol.RpcObserverRejectionKind.ClientStopped)
            {
                _observerRegistry.Remove(rejection.ObserverId, connection);
            }
        }

        private void OnConnectionEstablished(object sender, RpcConnectionEventArgs e)
        {
            using var activity = RpcServerTelemetry.StartActivityIfEnabled(RpcServerTelemetry.ConnectionActivity);
            activity?.SetTag("connection.id", e.ConnectionId);
            activity?.SetTag("remote.endpoint", e.RemoteEndPoint.ToString());
            activity?.SetTag("connection.event", "established");
            
            _logger.LogInformation("Connection established with {Endpoint} (ID: {ConnectionId})", 
                e.RemoteEndPoint, e.ConnectionId);
                
            RpcServerTelemetry.RecordConnection(true, e.RemoteEndPoint.ToString());
        }

        private void OnConnectionClosed(object sender, RpcConnectionEventArgs e)
        {
            using var activity = RpcServerTelemetry.StartActivityIfEnabled(RpcServerTelemetry.ConnectionActivity);
            activity?.SetTag("connection.id", e.ConnectionId);
            activity?.SetTag("remote.endpoint", e.RemoteEndPoint.ToString());
            activity?.SetTag("connection.event", "closed");
            
            _logger.LogInformation("Connection closed with {Endpoint} (ID: {ConnectionId})", 
                e.RemoteEndPoint, e.ConnectionId);
                
            RpcServerTelemetry.RecordConnection(false, e.RemoteEndPoint.ToString());
                
            // Remove both the transport id (the primary key) and the endpoint fallback used by
            // transports which cannot supply an id. Disposal tears down observer ownership.
            var endpointKey = e.RemoteEndPoint.ToString();
            var connectionKey = e.ConnectionId ?? endpointKey;
            _completedHandshakes.TryRemove(connectionKey, out _);
            _completedHandshakes.TryRemove(endpointKey, out _);
            if (_connections.TryRemove(connectionKey, out var connection)
                || _connections.TryRemove(endpointKey, out connection))
            {
                connection.Dispose();
                _logger.LogDebug("Removed and disposed connection {ConnectionId}", connectionKey);
            }
        }
    }
}
