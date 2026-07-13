using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Granville.Rpc.Configuration;
using Granville.Rpc.Telemetry;
using Granville.Rpc.Transport;
using Granville.Rpc.Zones;
using Orleans.Configuration;
using Orleans.CodeGeneration;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Serialization.Invocation;
using Orleans.Serialization.Session;
using Orleans.Metadata;

namespace Granville.Rpc
{
    /// <summary>
    /// Outside runtime client for RPC.
    /// This follows Orleans' pattern of separating implementation from public API.
    /// </summary>
    internal sealed class OutsideRpcClient : IDisposable
    {
        private readonly ILogger<OutsideRpcClient> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly RpcClientOptions _clientOptions;
        private readonly RpcTransportOptions _transportOptions;
        private readonly IRpcTransportFactory _transportFactory;
        private readonly RpcConnectionManager _connectionManager;
        private IClusterManifestProvider _manifestProvider;
        
        private readonly ConcurrentDictionary<Guid, PendingRequest> _pendingRequests
            = new ConcurrentDictionary<Guid, PendingRequest>();
        private readonly ConcurrentDictionary<string, IRpcTransport> _transports
            = new ConcurrentDictionary<string, IRpcTransport>();
        // A logical server id survives reconnect, while a transport/RpcConnection does not. Bind
        // the completion to the physical connection so a delayed packet from a superseded
        // transport cannot complete or authorize the replacement attempt (WP1.9 validation-2
        // V2-2).
        private readonly ConcurrentDictionary<string, HandshakeAttempt> _handshakeCompletions
            = new ConcurrentDictionary<string, HandshakeAttempt>();
        private readonly ConcurrentDictionary<RpcConnection, GrainId[]> _handshakeObserverSnapshots
            = new ConcurrentDictionary<RpcConnection, GrainId[]>();
        private readonly ConcurrentDictionary<string, RpcConnection> _validatedHandshakes
            = new ConcurrentDictionary<string, RpcConnection>();
        private readonly ConcurrentDictionary<string, ConnectionStateEntry> _connectionStates
            = new ConcurrentDictionary<string, ConnectionStateEntry>();
        // Loss-handling / reconnect-loop tasks per server, retained so StopAsync/Dispose can
        // await them: an unawaited loop can raise state events after Closed, leak a freshly
        // bound transport past shutdown, and its faults would go unobserved (validation-1 M1/M2).
        private readonly ConcurrentDictionary<string, Task> _lossHandlingTasks
            = new ConcurrentDictionary<string, Task>();
        private volatile bool _stopping;
        // Cancelled exactly once, when the client begins stopping or disposing. Reconnect-loop
        // tokens are created linked to this token, so a loop whose token source is created
        // after the stop signal fired still observes cancellation immediately — closing the
        // window where a stop landing between the loss handler's _stopping check and its
        // token-source registration cancelled nothing, letting the loop sleep out a full
        // backoff into the shutdown backstop (validation-2 V2-4). Deliberately never disposed:
        // a concurrent loss handler may be linking against the token, and a bare CTS holds no
        // resources worth racing that for.
        private readonly CancellationTokenSource _stoppingCts = new();

        /// <summary>
        /// Raised on every per-server connection state transition. Handlers are invoked
        /// synchronously from framework threads (transport callbacks, the reconnection loop,
        /// or the initial-connect path on the StartAsync thread) and must not block; handler
        /// exceptions are caught and logged. Events for one server are delivered one at a
        /// time, in transition order (see <see cref="ConnectionStateEntry.PendingEvents"/>);
        /// when transitions race, the delivering thread may be the one that caused the
        /// earlier transition.
        /// </summary>
        public event EventHandler<RpcConnectionStateChangedEventArgs> ConnectionStateChanged;

        /// <summary>
        /// A response-correlation entry tagged with the server the request was sent to, so a
        /// connection loss can fail exactly that server's in-flight requests.
        /// </summary>
        private sealed class PendingRequest
        {
            public PendingRequest(TaskCompletionSource<Protocol.RpcResponse> tcs, string serverId)
            {
                Tcs = tcs;
                ServerId = serverId;
            }

            public TaskCompletionSource<Protocol.RpcResponse> Tcs { get; }
            public string ServerId { get; }
        }

        /// <summary>
        /// The handshake completion for one physical connection attempt. A server id alone is
        /// not a sufficient correlation key: it is intentionally stable across reconnections.
        /// </summary>
        private sealed class HandshakeAttempt
        {
            public HandshakeAttempt(RpcConnection connection)
            {
                Connection = connection;
                Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public RpcConnection Connection { get; }
            public TaskCompletionSource<bool> Completion { get; }
        }

        /// <summary>
        /// Per-server connection state. Lives outside <see cref="RpcConnection"/> because a
        /// reconnect replaces the connection object (transports are single-use), while the
        /// logical server connection - and its state machine - survives the replacement.
        /// </summary>
        private sealed class ConnectionStateEntry
        {
            public readonly object Lock = new object();
            // Closed doubles as the "no connection yet" ground state.
            public RpcConnectionState State = RpcConnectionState.Closed;
            public IPEndPoint Endpoint;

            /// <summary>
            /// Set when a transport-level loss is observed while a connect attempt is in
            /// flight (state Connecting/Reconnecting). The attempt consumes it before
            /// transitioning to Connected, so a loss that lands after the handshake ack but
            /// before the transition cannot leave the client Connected on a dead transport.
            /// Guarded by <see cref="Lock"/>.
            /// </summary>
            public bool LossDuringConnect;

            /// <summary>
            /// Per-server state-change events awaiting delivery, in transition order. Events
            /// are enqueued at the moment their transition is decided (for guarded transitions,
            /// while <see cref="Lock"/> is still held) and delivered FIFO by a single drainer
            /// at a time, so delivery order always matches transition order — a loss landing
            /// between a Connected transition and its event can no longer deliver
            /// Connected→Reconnecting before Reconnecting→Connected (validation-2 V2-3).
            /// Guarded by locking the queue itself; user handlers run with no lock held.
            /// </summary>
            public readonly Queue<RpcConnectionStateChangedEventArgs> PendingEvents = new();

            /// <summary>Whether a thread is currently draining <see cref="PendingEvents"/>. Guarded by locking the queue.</summary>
            public bool DeliveringEvents;
        }
        
        private IGrainFactory _grainFactory;
        private IZoneDetectionStrategy _zoneDetectionStrategy;
        private Serializer _serializer;
        private SerializerSessionPool _sessionPool;
        private RpcSerializationSessionFactory _sessionFactory;
        private RpcObserverDirectory _observerDirectory;
        private bool _servicesConsumed = false;
        private readonly object _servicesLock = new object();

        public bool IsInitialized => _connectionManager?.GetAllConnections().Count > 0;
        public IServiceProvider ServiceProvider => _serviceProvider;
        public IGrainFactory GrainFactory
        {
            get
            {
                EnsureServicesResolved();
                return _grainFactory;
            }
        }

        public OutsideRpcClient(
            ILogger<OutsideRpcClient> logger,
            IServiceProvider serviceProvider,
            IOptions<RpcClientOptions> clientOptions,
            IOptions<RpcTransportOptions> transportOptions,
            IRpcTransportFactory transportFactory,
            ILoggerFactory loggerFactory,
            RpcSerializationSessionFactory sessionFactory)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _clientOptions = clientOptions?.Value ?? throw new ArgumentNullException(nameof(clientOptions));
            _transportOptions = transportOptions?.Value ?? throw new ArgumentNullException(nameof(transportOptions));
            _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
            
            _logger.LogTrace("OutsideRpcClient constructor called. ClientId: {ClientId}, Endpoints: {EndpointCount}", 
                _clientOptions.ClientId, _clientOptions.ServerEndpoints.Count);
            _connectionManager = new RpcConnectionManager(loggerFactory.CreateLogger<RpcConnectionManager>());
            _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
            
            _serializer = serviceProvider.GetRequiredService<Orleans.Serialization.Serializer>();
            _sessionPool = serviceProvider.GetRequiredService<SerializerSessionPool>();
            
            _logger.LogTrace("OutsideRpcClient constructor completed");
        }

        /// <summary>
        /// Consume services from the service provider to break circular dependencies.
        /// This must be called after the DI container is fully built.
        /// </summary>
        public void ConsumeServices()
        {
            lock (_servicesLock)
            {
                if (_servicesConsumed)
                {
                    return;
                }
                
                try
                {
                    _logger.LogTrace("ConsumeServices called");
                    
                    // Note: We delay the actual service resolution to avoid circular dependencies during startup
                    // The services will be resolved on first use instead
                    _logger.LogTrace("ConsumeServices marking as consumed without resolving services (lazy initialization)");
                    
                    _servicesConsumed = true;
                    _logger.LogTrace("ConsumeServices completed (services will be resolved on first use)");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in ConsumeServices. Stack trace: {StackTrace}", ex.StackTrace);
                    throw;
                }
            }
        }
        
        private void EnsureServicesResolved()
        {
            lock (_servicesLock)
            {
                if (_manifestProvider != null && _grainFactory != null)
                {
                    return;
                }
                
                try
                {
                    _logger.LogTrace("EnsureServicesResolved: Resolving services on first use");
                    
                    if (_manifestProvider == null)
                    {
                        _logger.LogTrace("Attempting to resolve IClusterManifestProvider with key 'rpc'");
                        _manifestProvider = ServiceProvider.GetRequiredKeyedService<IClusterManifestProvider>("rpc");
                        _logger.LogTrace("Successfully resolved IClusterManifestProvider: {Type}", _manifestProvider?.GetType().FullName ?? "null");
                    }
                    
                    if (_grainFactory == null)
                    {
                        _logger.LogTrace("Attempting to resolve IGrainFactory with key 'rpc'");
                        _grainFactory = ServiceProvider.GetRequiredKeyedService<IGrainFactory>("rpc");
                        _logger.LogTrace("Successfully resolved IGrainFactory: {Type}", _grainFactory?.GetType().FullName ?? "null");
                    }
                    
                    if (_zoneDetectionStrategy == null)
                    {
                        _logger.LogTrace("Attempting to resolve IZoneDetectionStrategy");
                        _zoneDetectionStrategy = ServiceProvider.GetService<IZoneDetectionStrategy>();
                        _logger.LogTrace("Resolved IZoneDetectionStrategy: {Type}", _zoneDetectionStrategy?.GetType().FullName ?? "null");
                        
                        // Set zone detection strategy if available
                        if (_zoneDetectionStrategy != null)
                        {
                            _connectionManager.SetZoneDetectionStrategy(_zoneDetectionStrategy);
                            _logger.LogInformation("Configured with zone detection strategy: {StrategyType}", 
                                _zoneDetectionStrategy.GetType().Name);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error resolving services. Stack trace: {StackTrace}", ex.StackTrace);
                    throw;
                }
            }
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting OutsideRpcClient {ClientId}", _clientOptions.ClientId);
            
            try
            {
                // Note: We don't call ConsumeServices here anymore to avoid potential deadlocks
                // during IHostedService startup. Services will be resolved on first use instead.
                _logger.LogTrace("StartAsync: Marking services as consumed for lazy initialization");
                lock (_servicesLock)
                {
                    _servicesConsumed = true;
                }
                
                // Check if we have any configured endpoints
                _logger.LogInformation("RPC client has {EndpointCount} configured endpoints", _clientOptions.ServerEndpoints.Count);
                if (_clientOptions.ServerEndpoints.Count == 0)
                {
                    _logger.LogWarning("RPC client started but no server endpoints configured. Client will not connect to any servers.");
                    return;
                }
                
                // Log the endpoints
                foreach (var endpoint in _clientOptions.ServerEndpoints)
                {
                    _logger.LogInformation("Configured endpoint: {Endpoint}", endpoint);
                }
                
                _logger.LogInformation("Connecting to {EndpointCount} initial servers", _clientOptions.ServerEndpoints.Count);
                await ConnectToInitialServersAsync(cancellationToken);
                _logger.LogInformation("OutsideRpcClient started successfully");
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("StartAsync was cancelled");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start OutsideRpcClient. Exception type: {ExceptionType}, Message: {Message}", 
                    ex.GetType().FullName, ex.Message);
                throw;
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Stopping OutsideRpcClient");

            _stopping = true;
            _stoppingCts.Cancel();

            // Wait for loss handlers / reconnect loops to unwind before tearing connections
            // down, so no state event is raised after the Closed transitions below and no
            // reconnect attempt can register a fresh transport past shutdown (validation-1
            // M1/M2). Cancellation makes the loops exit promptly; the bound is a backstop,
            // and the caller's token (e.g. the host's shutdown timeout) can cut it short
            // (validation-2 V2-4).
            await WaitForLossHandlingTasksAsync(TimeSpan.FromSeconds(10), cancellationToken);

            try
            {
                if (_observerDirectory is not null)
                {
                    await _observerDirectory.StopAsync().ConfigureAwait(false);
                }
                await DisconnectAllAsync();
                _logger.LogInformation("OutsideRpcClient stopped successfully");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while stopping OutsideRpcClient");
                throw;
            }
        }

        private async Task WaitForLossHandlingTasksAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            var pending = _lossHandlingTasks.Values.Where(t => !t.IsCompleted).ToList();
            if (pending.Count == 0)
            {
                return;
            }

            try
            {
                await Task.WhenAll(pending).WaitAsync(timeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning(
                    "Timed out after {Timeout} waiting for {Count} reconnection task(s) to stop; proceeding with shutdown",
                    timeout, pending.Count(t => !t.IsCompleted));
            }
            catch (OperationCanceledException)
            {
                // The caller's shutdown budget ran out before the backstop; shutdown proceeds
                // regardless — this wait exists for ordering, not correctness.
                _logger.LogWarning(
                    "Shutdown cancellation cut short the wait for {Count} reconnection task(s); proceeding with shutdown",
                    pending.Count(t => !t.IsCompleted));
            }
            catch (Exception ex)
            {
                // The tasks' real work logs its own failures; this await exists for ordering.
                _logger.LogDebug(ex, "A loss-handling task completed with an error during shutdown");
            }
        }

        // GetGrain methods removed - these are now in RpcClusterClient which delegates to InternalGrainFactory

        private async Task ConnectToInitialServersAsync(CancellationToken cancellationToken)
        {
            if (_clientOptions.ServerEndpoints.Count == 0)
            {
                throw new InvalidOperationException("No server endpoints configured");
            }

            // Connect to all configured endpoints
            var connectTasks = new System.Collections.Generic.List<Task>();
            foreach (var endpoint in _clientOptions.ServerEndpoints)
            {
                connectTasks.Add(ConnectToServerAsync(endpoint, null, cancellationToken));
            }

            await Task.WhenAll(connectTasks);
        }

        /// <summary>
        /// Gets the current state of the connection to the given server, or
        /// <see cref="RpcConnectionState.Closed"/> if the server is unknown.
        /// </summary>
        public RpcConnectionState GetConnectionState(string serverId)
        {
            if (serverId != null && _connectionStates.TryGetValue(serverId, out var entry))
            {
                lock (entry.Lock)
                {
                    return entry.State;
                }
            }

            return RpcConnectionState.Closed;
        }

        /// <summary>
        /// Gets a snapshot of the state of every known server connection.
        /// </summary>
        public IReadOnlyDictionary<string, RpcConnectionState> GetConnectionStates()
        {
            var snapshot = new Dictionary<string, RpcConnectionState>();
            foreach (var kvp in _connectionStates)
            {
                lock (kvp.Value.Lock)
                {
                    snapshot[kvp.Key] = kvp.Value.State;
                }
            }

            return snapshot;
        }

        /// <summary>
        /// Queues a state-change event for in-order delivery and delivers whatever is pending.
        /// For transitions decided under the entry lock, call <see cref="EnqueueStateChangeEvent"/>
        /// while still holding it and <see cref="DrainStateChangeEvents"/> after releasing it, so
        /// no competing transition can observe the new state before its event is in the queue.
        /// </summary>
        private void RaiseConnectionStateChanged(ConnectionStateEntry entry, RpcConnectionStateChangedEventArgs args)
        {
            EnqueueStateChangeEvent(entry, args);
            DrainStateChangeEvents(entry);
        }

        private static void EnqueueStateChangeEvent(ConnectionStateEntry entry, RpcConnectionStateChangedEventArgs args)
        {
            lock (entry.PendingEvents)
            {
                entry.PendingEvents.Enqueue(args);
            }
        }

        private void DrainStateChangeEvents(ConnectionStateEntry entry)
        {
            lock (entry.PendingEvents)
            {
                if (entry.DeliveringEvents)
                {
                    // The draining thread re-checks the queue before it exits, so it will
                    // deliver anything enqueued up to this point — in order.
                    return;
                }

                entry.DeliveringEvents = true;
            }

            while (true)
            {
                RpcConnectionStateChangedEventArgs next;
                lock (entry.PendingEvents)
                {
                    if (entry.PendingEvents.Count == 0)
                    {
                        entry.DeliveringEvents = false;
                        return;
                    }

                    next = entry.PendingEvents.Dequeue();
                }

                DeliverConnectionStateChanged(next);
            }
        }

        private void DeliverConnectionStateChanged(RpcConnectionStateChangedEventArgs args)
        {
            _logger.LogInformation("RPC connection state changed: {Transition}", args);

            var handlers = ConnectionStateChanged;
            if (handlers == null)
            {
                return;
            }

            foreach (EventHandler<RpcConnectionStateChangedEventArgs> handler in handlers.GetInvocationList())
            {
                try
                {
                    handler(this, args);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "ConnectionStateChanged handler threw for transition {Transition}", args);
                }
            }
        }

        /// <summary>
        /// Unconditionally moves the server's state machine to <paramref name="newState"/> and
        /// raises the event. Guarded transitions (where the current state decides the outcome)
        /// take the entry lock at the call site instead.
        /// </summary>
        private void TransitionState(string serverId, IPEndPoint endpoint, RpcConnectionState newState,
            int attemptNumber = 0, Exception exception = null, bool isReconnection = false)
        {
            var entry = _connectionStates.GetOrAdd(serverId, _ => new ConnectionStateEntry());
            lock (entry.Lock)
            {
                var previous = entry.State;
                entry.State = newState;
                if (endpoint != null)
                {
                    entry.Endpoint = endpoint;
                }
                else
                {
                    endpoint = entry.Endpoint;
                }

                EnqueueStateChangeEvent(entry, new RpcConnectionStateChangedEventArgs(
                    serverId, endpoint, previous, newState, attemptNumber, exception, isReconnection));
            }

            DrainStateChangeEvents(entry);
        }

        /// <summary>
        /// Connects to a specific server endpoint.
        /// </summary>
        public Task ConnectToServerAsync(IPEndPoint endpoint, string serverId = null, CancellationToken cancellationToken = default)
        {
            serverId ??= $"server-{endpoint.Address}:{endpoint.Port}";
            return ConnectToServerCoreAsync(endpoint, serverId, cancellationToken, isReconnection: false, attemptNumber: 0);
        }

        private async Task ConnectToServerCoreAsync(IPEndPoint endpoint, string serverId, CancellationToken cancellationToken,
            bool isReconnection, int attemptNumber)
        {
            using var activity = RpcClientTelemetry.StartActivityIfEnabled(RpcClientTelemetry.ConnectionActivity);
            activity?.SetTag("server.id", serverId);
            activity?.SetTag("server.endpoint", endpoint.ToString());
            
            var stopwatch = Stopwatch.StartNew();

            _logger.LogInformation("Connecting to RPC server {ServerId} at {Endpoint}", serverId, endpoint);
            _validatedHandshakes.TryRemove(serverId, out _);

            RpcClientTelemetry.RecordConnection("attempt", true, 0, serverId);

            if (!isReconnection)
            {
                TransitionState(serverId, endpoint, RpcConnectionState.Connecting);
            }

            // Forget losses observed for previous attempts' transports; only a loss of the
            // transport this attempt is about to create should fail this attempt.
            var stateEntry = _connectionStates.GetOrAdd(serverId, _ => new ConnectionStateEntry());
            lock (stateEntry.Lock)
            {
                stateEntry.LossDuringConnect = false;
            }
            
            var transport = _transportFactory.CreateTransport(_serviceProvider);
            
            // Create connection wrapper and subscribe to events BEFORE connecting
            var connection = new RpcConnection(serverId, endpoint, transport, _logger);
            connection.DataReceived += OnDataReceived;
            connection.ConnectionEstablished += OnConnectionEstablished;
            connection.ConnectionClosed += OnConnectionClosed;
            
            // Track the transport BEFORE connecting so event handlers are ready
            _logger.LogTrace("RPC Client: Tracking transport for {ServerId} before connection", serverId);
            _transports[serverId] = transport;
            
            // Add to connection manager BEFORE connecting so it's ready to handle events
            _logger.LogTrace("RPC Client: Adding connection to manager for {ServerId} before connection", serverId);
            await _connectionManager.AddConnectionAsync(serverId, connection);
            
            // Register a handshake completion source before connecting so the ack handler can
            // report success or contract-validation failure back to this call.
            var handshakeAttempt = new HandshakeAttempt(connection);
            _handshakeCompletions[serverId] = handshakeAttempt;

            try
            {
                // Connect to the server - now all event handlers are ready
                _logger.LogTrace("RPC Client: About to call transport.ConnectAsync for {ServerId} at {Endpoint}", serverId, endpoint);
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connectCts.CancelAfter(_clientOptions.ConnectionTimeoutMs);
                    try
                    {
                        await transport.ConnectAsync(endpoint, connectCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            $"Timed out connecting to RPC server {serverId} at {endpoint} after {_clientOptions.ConnectionTimeoutMs}ms");
                    }
                }
                _logger.LogTrace("RPC Client: transport.ConnectAsync completed successfully for {ServerId}", serverId);

                // Send handshake
                _logger.LogTrace("RPC Client: About to send handshake to {ServerId}", serverId);
                await SendHandshake(connection);
                _logger.LogTrace("RPC Client: Handshake sent successfully to {ServerId}", serverId);

                // Wait for the acknowledgment: protocol version and interface contract hashes
                // are validated in HandleHandshakeAck, so mismatches fail the connect loudly here.
                // Bounded by ConnectionTimeoutMs like the transport connect above, so a half-open
                // peer (transport alive, handshake never acknowledged) costs at most the
                // configured budget per attempt instead of a hard-coded wait (validation-1 H1a).
                using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    handshakeCts.CancelAfter(_clientOptions.ConnectionTimeoutMs);
                    try
                    {
                        await handshakeAttempt.Completion.Task.WaitAsync(handshakeCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            $"Timed out waiting for handshake acknowledgment from RPC server {serverId} at {endpoint} after {_clientOptions.ConnectionTimeoutMs}ms");
                    }
                }

                stopwatch.Stop();
                _logger.LogInformation("Successfully connected to RPC server {ServerId}", serverId);

                RpcClientTelemetry.RecordConnection("established", true, stopwatch.Elapsed.TotalMilliseconds, serverId);

                // The Connected event fires only now - after handshake validation and manifest
                // update - so handlers can immediately issue grain calls (the documented
                // re-registration hook for application-level subscriptions). The transition is
                // guarded: a transport-level loss that landed after the handshake ack was
                // processed but before this point must fail the attempt, not be swallowed -
                // otherwise the client would sit Connected on a dead transport with no further
                // loss event ever arriving (validation-1 H1b).
                lock (stateEntry.Lock)
                {
                    if (stateEntry.LossDuringConnect)
                    {
                        stateEntry.LossDuringConnect = false;
                        throw new RpcConnectionLostException(serverId, endpoint,
                            $"Connection to RPC server {serverId} at {endpoint} was lost before the connection became usable.");
                    }

                    connection.IsAvailable = true;
                    var previousState = stateEntry.State;
                    stateEntry.State = RpcConnectionState.Connected;
                    stateEntry.Endpoint = endpoint;

                    // Enqueued while the lock is still held: a loss handler cannot observe the
                    // Connected state (it takes this lock) before this event is in the queue,
                    // so its Connected→Reconnecting can never be delivered ahead of this
                    // Connected event (validation-2 V2-3). Delivery happens below, lock-free.
                    EnqueueStateChangeEvent(stateEntry, new RpcConnectionStateChangedEventArgs(
                        serverId, endpoint, previousState, RpcConnectionState.Connected, attemptNumber, exception: null, isReconnection: isReconnection));
                }

                DrainStateChangeEvents(stateEntry);
            }
            catch (Exception ex)
            {
                _handshakeObserverSnapshots.TryRemove(connection, out _);
                stopwatch.Stop();
                _logger.LogError(ex, "Failed to connect to RPC server {ServerId} at {Endpoint}", serverId, endpoint);

                RpcClientTelemetry.RecordConnection("established", false, stopwatch.Elapsed.TotalMilliseconds, serverId, ex.GetType().Name);

                // Clean up on failure. During reconnection the (dead) connection entry and its
                // zone mappings are kept as routing placeholders so zone-targeted requests keep
                // failing fast instead of being rerouted; the reconnect loop owns final cleanup.
                connection.Dispose();
                if (isReconnection)
                {
                    if (_transports.TryRemove(serverId, out var failedTransport))
                    {
                        failedTransport.Dispose();
                    }
                }
                else
                {
                    await _connectionManager.RemoveConnectionAsync(serverId);
                    _transports.TryRemove(serverId, out _);
                    transport.Dispose();
                    TransitionState(serverId, endpoint, RpcConnectionState.Failed, attemptNumber, ex);
                }

                throw;
            }
            finally
            {
                _handshakeCompletions.TryRemove(
                    new KeyValuePair<string, HandshakeAttempt>(serverId, handshakeAttempt));
            }
        }

        private async Task DisconnectAllAsync()
        {
            var connections = _connectionManager.GetAllConnections();
            foreach (var kvp in connections)
            {
                // Deliberate shutdown: never a failure signal, never triggers reconnection.
                if (GetConnectionState(kvp.Key) != RpcConnectionState.Closed)
                {
                    TransitionState(kvp.Key, kvp.Value.Endpoint, RpcConnectionState.Closed);
                }

                _validatedHandshakes.TryRemove(kvp.Key, out _);

                await _connectionManager.RemoveConnectionAsync(kvp.Key);

                // Dispose the transport for this connection
                if (_transports.TryRemove(kvp.Key, out var transport))
                {
                    try
                    {
                        await transport.StopAsync(CancellationToken.None);
                        transport.Dispose();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error disposing transport for server {ServerId}", kvp.Key);
                    }
                }
            }
        }

        private void EnsureConnected()
        {
            var connectionCount = _connectionManager?.GetAllConnections().Count ?? 0;
            _logger.LogTrace("EnsureConnected called, connection count = {ConnectionCount}", connectionCount);
            if (connectionCount == 0)
            {
                throw new InvalidOperationException("RPC client is not connected to any servers");
            }
        }

        // GetGrainFactory removed - now using InternalGrainFactory property set in ConsumeServices

        private async void OnDataReceived(object sender, RpcDataReceivedEventArgs e)
        {
            try
            {
                _logger.LogTrace("RPC Client OnDataReceived: Received {ByteCount} bytes from {Endpoint}, ConnectionId: {ConnectionId}", 
                    e.Data.Length, e.RemoteEndPoint, e.ConnectionId);
                
                // Deserialize the message
                var messageSerializer = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
                var message = messageSerializer.DeserializeMessage(e.Data);
                _logger.LogTrace("RPC Client OnDataReceived: Deserialized message type: {MessageType}", message.GetType().Name);

                // Handle different message types
                switch (message)
                {
                    case Protocol.RpcHandshake handshake:
                        _logger.LogInformation("Received handshake response from server {ServerId}", handshake.ClientId);
                        break;
                        
                    case Protocol.RpcHandshakeAck handshakeAck:
                        // Extract server ID from connection that sent this
                        var serverId = e.ConnectionId ?? "unknown";
                        await HandleHandshakeAck(handshakeAck, serverId, sender as RpcConnection);
                        break;
                        
                    case Protocol.RpcResponse response:
                        HandleResponse(response);
                        break;

                    case Protocol.RpcObserverRequest observerRequest:
                        HandleObserverRequest(observerRequest, sender as RpcConnection);
                        break;
                        
                    case Protocol.RpcHeartbeat heartbeat:
                        _logger.LogDebug("Received heartbeat from server {ServerId}", heartbeat.SourceId);
                        break;
                        
                    default:
                        _logger.LogWarning("Received unexpected message type: {Type}", message.GetType().Name);
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing received data from server");
            }
        }

        private async Task HandleHandshakeAck(
            Protocol.RpcHandshakeAck handshakeAck,
            string serverId,
            RpcConnection? sourceConnection)
        {
            _logger.LogInformation("Received handshake acknowledgment from server {ServerId}, manifest included: {HasManifest}, zone: {ZoneId}",
                handshakeAck.ServerId, handshakeAck.GrainManifest != null, handshakeAck.ZoneId);

            if (sourceConnection is null)
            {
                _logger.LogError(
                    "Ignoring handshake acknowledgment for server {ServerId}: it did not identify its physical RPC connection",
                    serverId);
                return;
            }

            // A logical server id is reused for reconnects. Check the active physical attempt
            // before validating or mutating any state: an old ack can otherwise both complete
            // the replacement TCS and make the old connection callback-authorized.
            if (!_handshakeCompletions.TryGetValue(serverId, out var handshakeAttempt)
                || !ReferenceEquals(handshakeAttempt.Connection, sourceConnection)
                || !ReferenceEquals(_connectionManager.GetConnection(serverId), sourceConnection))
            {
                _logger.LogWarning(
                    "Ignoring handshake acknowledgment for server {ServerId} from a superseded or inactive physical connection",
                    serverId);
                return;
            }

            // Fail loudly on protocol or contract mismatch before any request can flow.
            try
            {
                Protocol.RpcContractValidator.ValidateProtocolVersion(handshakeAck.ProtocolVersion, handshakeAck.ServerId);

                if (handshakeAck.GrainManifest != null)
                {
                    Protocol.RpcContractValidator.ValidateInterfaceContracts(
                        handshakeAck.GrainManifest.InterfaceContractHashes,
                        GetLocalGrainInterfacesById());
                }
            }
            catch (Exception validationError)
            {
                _validatedHandshakes.TryRemove(
                    new KeyValuePair<string, RpcConnection>(serverId, sourceConnection));
                _logger.LogCritical(validationError,
                    "Handshake validation failed for server {ServerId}; closing connection. No requests will be sent.", serverId);
                // The connect attempt owns cleanup of its exact connection and transport. Do
                // not remove server-id keyed state here: a newer attempt could have replaced it.
                handshakeAttempt.Completion.TrySetException(validationError);
                return;
            }

            // Protocol and interface contracts for this physical connection are validated.
            // Install callback admission before any manifest-update await: the server registers
            // the replay snapshot before sending this ordered ack and may legitimately send a
            // callback immediately after it. Public Connected is still delayed until all
            // manifest/zone/replay reconciliation below completes.
            _validatedHandshakes[serverId] = sourceConnection;

            try
            {
                if (handshakeAck.GrainManifest != null)
                {
                    _logger.LogInformation("Handshake manifest details: {GrainCount} grains, {InterfaceCount} interfaces, {MappingCount} mappings",
                        handshakeAck.GrainManifest.GrainProperties?.Count ?? 0,
                        handshakeAck.GrainManifest.InterfaceProperties?.Count ?? 0,
                        handshakeAck.GrainManifest.InterfaceToGrainMappings?.Count ?? 0);
                }

                // Reconcile this server's zone mappings with the fresh acknowledgment: its claimed
                // zones are (re)mapped and zones it no longer claims are pruned, so a server that
                // restarts owning a different zone cannot keep receiving its old zone's traffic
                // (validation-1 M4). The connection itself is already registered by the connect path.
                _connectionManager.RefreshServerZoneMappings(serverId, handshakeAck.ZoneId, handshakeAck.ZoneToServerMapping);

                // Update the manifest provider with server's grain manifest
                if (handshakeAck.GrainManifest != null)
                {
                    EnsureServicesResolved();
                    // Cast to the concrete type to access the UpdateFromServerAsync method
                    if (_manifestProvider is MultiServerManifestProvider multiServerManifestProvider)
                    {
                        await multiServerManifestProvider.UpdateFromServerAsync(serverId, handshakeAck.GrainManifest);
                        _logger.LogInformation("Updated manifest for server {ServerId} with {GrainCount} grains and {InterfaceCount} interfaces",
                            serverId,
                            handshakeAck.GrainManifest.GrainProperties.Count,
                            handshakeAck.GrainManifest.InterfaceProperties.Count);
                    }
                    else
                    {
                        _logger.LogWarning("Manifest provider is not MultiServerManifestProvider, cannot update from server");
                    }
                }
                else
                {
                    _logger.LogWarning("Server handshake acknowledgment did not include grain manifest");
                }

                ReconcileHandshakeObserverSnapshot(sourceConnection);
                handshakeAttempt.Completion.TrySetResult(true);
            }
            catch (Exception completionError)
            {
                _validatedHandshakes.TryRemove(
                    new KeyValuePair<string, RpcConnection>(serverId, sourceConnection));
                _handshakeObserverSnapshots.TryRemove(sourceConnection, out _);
                handshakeAttempt.Completion.TrySetException(completionError);
                throw;
            }
        }

        /// <summary>
        /// Builds a map of grain interface type id to locally loaded CLR interface type,
        /// used to validate the server's published contract hashes. Fails closed: an
        /// enumeration or resolution failure here would silently disable contract validation
        /// ("no shared interfaces" is treated as success), so it propagates and fails the
        /// handshake instead of being reduced to a warning log.
        /// </summary>
        private IReadOnlyDictionary<string, Type> GetLocalGrainInterfacesById()
        {
            GrainTypeOptions grainTypeOptions;
            GrainInterfaceTypeResolver interfaceTypeResolver;
            try
            {
                grainTypeOptions = _serviceProvider.GetRequiredService<IOptions<GrainTypeOptions>>().Value;
                interfaceTypeResolver = _serviceProvider.GetRequiredService<GrainInterfaceTypeResolver>();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Cannot validate interface contracts: failed to enumerate local grain interfaces. " +
                    "Contract validation refuses to run blind — with no local interface map every remote hash would pass unchecked.",
                    ex);
            }

            var result = Protocol.RpcContractValidator.BuildLocalInterfaceMap(
                grainTypeOptions.Interfaces,
                type => interfaceTypeResolver.GetGrainInterfaceType(type).ToString());

            if (result.Count == 0)
            {
                _logger.LogWarning(
                    "No local grain interfaces are registered; interface contract validation is skipped for this connection. " +
                    "If this client is expected to call grains, its interface assemblies are not registered.");
            }

            return result;
        }

        private void HandleResponse(Protocol.RpcResponse response)
        {
            _logger.LogTrace("RPC Client HandleResponse: Received response for request {RequestId}, Success: {Success}, ErrorMessage: {ErrorMessage}", 
                response.RequestId, response.Success, response.ErrorMessage);
                
            if (_pendingRequests.TryRemove(response.RequestId, out var pending))
            {
                // Always complete with the response; callers inspect Success and surface
                // transport-level failures with call-site context.
                pending.Tcs.TrySetResult(response);
            }
            else
            {
                _logger.LogWarning("Received response for unknown request {RequestId}", response.RequestId);
            }
        }

        private Task SendHandshake(RpcConnection connection)
        {
            _logger.LogTrace("RPC Client SendHandshake: Creating handshake message for {ServerId}", connection.ServerId);
            var observerIds = GetObserverDirectory().GetLiveObserverIds();
            _handshakeObserverSnapshots[connection] = observerIds;
            var handshake = new Protocol.RpcHandshake
            {
                ClientId = _clientOptions.ClientId,
                ProtocolVersion = Protocol.RpcProtocolVersion.Current,
                Features = new[] { "basic-rpc", "observers" },
                ObserverIds = observerIds
            };

            _logger.LogTrace("RPC Client SendHandshake: Getting message serializer");
            var messageSerializer = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
            _logger.LogTrace("RPC Client SendHandshake: Serializing handshake message");
            var data = messageSerializer.SerializeMessage(handshake);
            _logger.LogTrace("RPC Client SendHandshake: Handshake serialized to {ByteCount} bytes", data.Length);
            
            _logger.LogInformation("Sent handshake to server {ServerId}", connection.ServerId);
            _logger.LogTrace("RPC Client SendHandshake: About to call connection.SendAsync");
            var sendTask = connection.SendAsync(data, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
            _logger.LogTrace("RPC Client SendHandshake: connection.SendAsync call initiated");
            return sendTask;
        }

        private void OnConnectionEstablished(object sender, RpcConnectionEventArgs e)
        {
            _logger.LogInformation("Connected to RPC server {ServerId} at {Endpoint}", e.ConnectionId, e.RemoteEndPoint);
        }

        private void OnConnectionClosed(object sender, RpcConnectionEventArgs e)
        {
            _logger.LogWarning("Connection to RPC server {ServerId} at {Endpoint} closed", e.ConnectionId, e.RemoteEndPoint);

            if (e.ConnectionId == null)
            {
                return;
            }

            if (sender is not RpcConnection sourceConnection
                || !ReferenceEquals(_connectionManager.GetConnection(e.ConnectionId), sourceConnection))
            {
                _logger.LogDebug(
                    "Ignoring close from superseded physical connection for RPC server {ServerId}",
                    e.ConnectionId);
                return;
            }

            // Move off the transport callback thread before touching locks or doing IO. The
            // task is retained so StopAsync/Dispose can await it (one loss handler runs per
            // server at a time: HandleConnectionLossAsync no-ops unless it wins the state
            // transition under the entry lock).
            var serverId = e.ConnectionId;
            var endpoint = e.RemoteEndPoint;
            _validatedHandshakes.TryRemove(
                new KeyValuePair<string, RpcConnection>(serverId, sourceConnection));
            var lossTask = Task.Run(() => HandleConnectionLossAsync(serverId, endpoint, sourceConnection));
            // Compose rather than overwrite: a loss reported while a reconnect loop is already
            // running for this server spawns a short no-op handler, which must not displace
            // the long-running loop from shutdown tracking.
            _lossHandlingTasks.AddOrUpdate(serverId, lossTask,
                (_, existing) => existing.IsCompleted ? lossTask : Task.WhenAll(existing, lossTask));
        }

        /// <summary>
        /// Reacts to loss of an <em>established</em> connection: fails that server's in-flight
        /// requests fast with <see cref="RpcConnectionLostException"/> (this also faults active
        /// async-enumerable streams promptly - their polls are ordinary pending requests),
        /// then either reconnects with exponential backoff + jitter or (reconnection disabled)
        /// cleans up immediately. A loss observed while a connect attempt is in flight
        /// (Connecting/Reconnecting) is routed to that attempt instead of being dropped: the
        /// handshake wait is faulted and the loss recorded so the attempt fails and its owner
        /// (the initial-connect caller or the reconnect loop) decides what happens next
        /// (validation-1 H1). Deliberate shutdown is handled by <see cref="StopAsync"/>.
        /// </summary>
        private async Task HandleConnectionLossAsync(
            string serverId,
            IPEndPoint endpoint,
            RpcConnection sourceConnection)
        {
            if (_stopping)
            {
                return;
            }

            if (!ReferenceEquals(_connectionManager.GetConnection(serverId), sourceConnection))
            {
                _logger.LogDebug(
                    "Ignoring loss from superseded physical connection for RPC server {ServerId}",
                    serverId);
                return;
            }

            var reconnection = _clientOptions.Reconnection;
            var entry = _connectionStates.GetOrAdd(serverId, _ => new ConnectionStateEntry());
            CancellationTokenSource reconnectCts = null;
            RpcConnectionLostException lostException = null;
            lock (entry.Lock)
            {
                if (entry.State == RpcConnectionState.Connecting || entry.State == RpcConnectionState.Reconnecting)
                {
                    // A connect attempt owns this server right now. Fail it: fault the
                    // handshake wait (a no-op if the ack already completed it) and set the
                    // flag the attempt checks before transitioning to Connected.
                    entry.LossDuringConnect = true;
                    if (_handshakeCompletions.TryGetValue(serverId, out var pendingHandshake)
                        && ReferenceEquals(pendingHandshake.Connection, sourceConnection))
                    {
                        pendingHandshake.Completion.TrySetException(new RpcConnectionLostException(
                            serverId, endpoint ?? entry.Endpoint,
                            $"Connection to RPC server {serverId} was lost during the connection attempt."));
                    }

                    return;
                }

                if (entry.State != RpcConnectionState.Connected)
                {
                    return;
                }

                endpoint ??= entry.Endpoint;
                lostException = new RpcConnectionLostException(
                    serverId, endpoint, $"Connection to RPC server {serverId} at {endpoint} was lost.");

                // Set the state before failing pending work so requests racing this handler
                // observe the not-Connected state and fail fast rather than being sent into a
                // dead transport.
                if (reconnection.Enabled)
                {
                    entry.State = RpcConnectionState.Reconnecting;
                    // Linked to the stopping token: a stop that has already fired (or fires
                    // later) cancels this loop even if it landed between this handler's
                    // _stopping check and this point (validation-2 V2-4).
                    reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(_stoppingCts.Token);

                    // Enqueued under the lock so this event's queue position matches the
                    // transition's order relative to the Connected event it follows (V2-3).
                    EnqueueStateChangeEvent(entry, new RpcConnectionStateChangedEventArgs(
                        serverId, endpoint, RpcConnectionState.Connected, RpcConnectionState.Reconnecting,
                        attemptNumber: 0, exception: lostException));
                }
                else
                {
                    entry.State = RpcConnectionState.Failed;
                }
            }

            if (reconnection.Enabled)
            {
                DrainStateChangeEvents(entry);
            }
            // Reconnection disabled: the Connected -> Failed event is raised below, only after
            // the cleanup it announces has completed (validation-1 H2).

            // Keep the connection entry (and thus its zone mappings) as a routing placeholder
            // while reconnecting, but stop the fallback path from preferring it over healthy
            // connections.
            var staleConnection = _connectionManager.GetConnection(serverId);
            if (staleConnection != null)
            {
                staleConnection.IsAvailable = false;
            }

            // Fail-fast semantics: in-flight work on this connection errors now, with a typed
            // exception, instead of waiting out request timeouts or hanging forever.
            FailPendingRequestsForServer(serverId, lostException);

            // The transport is dead either way; dispose it. The manager entry and manifest are
            // retained while reconnecting so existing grain references stay resolvable.
            if (_transports.TryRemove(serverId, out var deadTransport))
            {
                try
                {
                    await deadTransport.StopAsync(CancellationToken.None);
                    deadTransport.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error disposing transport for server {ServerId}", serverId);
                }
            }

            if (!reconnection.Enabled)
            {
                // Cleanup first, then announce: a Failed handler must observe the removal the
                // transition promises (spec: "transitions to Failed and is removed").
                await CleanupAbandonedConnectionAsync(serverId);
                RaiseConnectionStateChanged(entry, new RpcConnectionStateChangedEventArgs(
                    serverId, endpoint, RpcConnectionState.Connected, RpcConnectionState.Failed,
                    attemptNumber: 0, exception: lostException));
                return;
            }

            try
            {
                await ReconnectLoopAsync(serverId, endpoint, entry, reconnectCts.Token);
            }
            finally
            {
                // Disposing the linked source also unregisters it from _stoppingCts.
                reconnectCts.Dispose();
            }
        }

        private async Task ReconnectLoopAsync(string serverId, IPEndPoint endpoint, ConnectionStateEntry entry, CancellationToken cancellationToken)
        {
            var options = _clientOptions.Reconnection;
            Exception lastError = null;
            var attempt = 0;

            while (options.MaxAttempts < 0 || attempt < options.MaxAttempts)
            {
                attempt++;

                try
                {
                    await Task.Delay(ComputeReconnectDelay(attempt, options), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return; // Deliberate stop; StopAsync transitions the state to Closed.
                }

                if (_stopping)
                {
                    return;
                }

                _logger.LogInformation("Reconnect attempt {Attempt}/{MaxAttempts} to RPC server {ServerId} at {Endpoint}",
                    attempt, options.MaxAttempts < 0 ? "unlimited" : options.MaxAttempts.ToString(), serverId, endpoint);

                try
                {
                    await ConnectToServerCoreAsync(endpoint, serverId, cancellationToken, isReconnection: true, attemptNumber: attempt);
                    return; // Success: the connect path transitioned to Connected(IsReconnection).
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A deliberate stop can surface inside the attempt as something other than
                    // OperationCanceledException (e.g. the transport rewrites cancellation, or
                    // DisconnectAllAsync stops the attempt's transport underneath it). That is
                    // not a failed attempt to report: exit silently so no Reconnecting event is
                    // raised after the client is Closed (validation-1 M1).
                    if (_stopping || cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    lastError = ex;
                    _logger.LogWarning(ex, "Reconnect attempt {Attempt} to RPC server {ServerId} failed", attempt, serverId);

                    // Progress update for observers (state stays Reconnecting): carries the
                    // attempt number and the error, e.g. a contract-validation failure.
                    RaiseConnectionStateChanged(entry, new RpcConnectionStateChangedEventArgs(
                        serverId, endpoint, RpcConnectionState.Reconnecting, RpcConnectionState.Reconnecting, attempt, ex));
                }
            }

            // Attempts exhausted. Guard against a racing StopAsync having already closed us.
            lock (entry.Lock)
            {
                if (entry.State != RpcConnectionState.Reconnecting)
                {
                    return;
                }

                entry.State = RpcConnectionState.Failed;
            }

            _logger.LogError(lastError,
                "Reconnection to RPC server {ServerId} at {Endpoint} abandoned after {Attempts} attempts",
                serverId, endpoint, attempt);

            // Cleanup precedes the event (validation-1 H2): the state is already Failed, so
            // requests racing the cleanup still fail fast with the typed exception, and a
            // Failed handler observes the post-removal world the transition announces.
            await CleanupAbandonedConnectionAsync(serverId);

            RaiseConnectionStateChanged(entry, new RpcConnectionStateChangedEventArgs(
                serverId, endpoint, RpcConnectionState.Reconnecting, RpcConnectionState.Failed, attempt, lastError));
        }

        internal static TimeSpan ComputeReconnectDelay(int attempt, Configuration.RpcReconnectionOptions options)
        {
            var raw = options.InitialDelayMs * Math.Pow(options.BackoffMultiplier, attempt - 1);
            // 0 × ∞ = NaN: InitialDelayMs = 0 with unlimited attempts overflows Math.Pow to
            // +∞ around attempt 1024, and NaN would make TimeSpan.FromMilliseconds throw -
            // inside the reconnect loop, stranding the connection in Reconnecting forever
            // (validation-1 M3). An overflowed backoff means "the cap", not "crash".
            var capped = double.IsNaN(raw) ? options.MaxDelayMs : Math.Min(raw, options.MaxDelayMs);
            var jitter = 1.0 + ((Random.Shared.NextDouble() * 2.0) - 1.0) * options.JitterFactor;
            return TimeSpan.FromMilliseconds(Math.Max(0.0, capped * jitter));
        }

        /// <summary>
        /// Final cleanup for a connection that will not come back (Failed): removes the
        /// connection entry with its zone mappings and the server's manifest.
        /// </summary>
        private async Task CleanupAbandonedConnectionAsync(string serverId)
        {
            await _connectionManager.RemoveConnectionAsync(serverId);

            try
            {
                EnsureServicesResolved();
                if (_manifestProvider is MultiServerManifestProvider multiServerManifestProvider)
                {
                    await multiServerManifestProvider.RemoveServerManifestAsync(serverId);
                    _logger.LogInformation("Removed manifest for abandoned server {ServerId}", serverId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error removing manifest for abandoned server {ServerId}", serverId);
            }
        }

        /// <summary>
        /// Marks an abandoned pending-request completion source as observed. A request that
        /// ends by throwing its own exception (timeout, post-registration state re-check) can
        /// race <see cref="FailPendingRequestsForServer"/>, which faults the same completion
        /// source; nothing awaits it afterwards, so without this the fault surfaces as
        /// <c>TaskScheduler.UnobservedTaskException</c> (validation-1 L3).
        /// </summary>
        private static void ObserveAbandonedRequest(TaskCompletionSource<Protocol.RpcResponse> tcs)
        {
            _ = tcs.Task.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void FailPendingRequestsForServer(string serverId, RpcConnectionLostException exception)
        {
            foreach (var kvp in _pendingRequests)
            {
                if (!string.Equals(kvp.Value.ServerId, serverId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (_pendingRequests.TryRemove(kvp.Key, out var pending))
                {
                    _logger.LogDebug("Failing in-flight request {MessageId} to lost server {ServerId}", kvp.Key, serverId);
                    pending.Tcs.TrySetException(exception);
                }
            }
        }

        /// <summary>
        /// Fails fast when the resolved connection is not usable (e.g. Reconnecting), instead
        /// of queueing the request, letting it time out against a dead transport, or silently
        /// reaching a different server.
        /// </summary>
        private void ThrowIfConnectionNotUsable(RpcConnection connection)
        {
            var state = GetConnectionState(connection.ServerId);
            if (state != RpcConnectionState.Connected)
            {
                throw new RpcConnectionLostException(connection.ServerId, connection.Endpoint,
                    $"Connection to RPC server {connection.ServerId} at {connection.Endpoint} is {state}; the request was not sent.");
            }
        }

        /// <summary>
        /// Sends a request, retrying on timeout up to <see cref="RpcClientOptions.MaxRetryAttempts"/>
        /// additional times with <see cref="RpcClientOptions.RetryDelayMs"/> between attempts
        /// (retries are disabled by default). Only timeouts are retried (not e.g. serialization or
        /// authorization failures, which would fail identically on every attempt), and methods
        /// resolved to <see cref="RpcDeliveryMode.Unreliable"/> are never retried - their callers
        /// have accepted response loss, and replaying a stale unreliable message (e.g. a position
        /// update) is worse than dropping it. Each retry re-invokes the grain method under a fresh
        /// MessageId, so a grain method whose original response was merely lost or slow (rather
        /// than never processed) may be invoked more than once - non-idempotent methods should
        /// account for this before opting into retries.
        /// </summary>
        internal async Task<Protocol.RpcResponse> SendRequestAsync(Protocol.RpcRequest request, RpcDeliveryMode deliveryMode, string methodName = "unknown")
        {
            var maxAttempts = deliveryMode == RpcDeliveryMode.Unreliable
                ? 1
                : 1 + Math.Max(0, _clientOptions.MaxRetryAttempts);
            for (var attempt = 1; ; attempt++)
            {
                if (attempt > 1)
                {
                    // Mint a fresh correlation ID per physical attempt. The server echoes
                    // RpcRequest.MessageId back as RpcResponse.RequestId, so reusing the original
                    // attempt's ID here would let a late response to the abandoned attempt (which
                    // was merely slow, not lost) be misattributed to this attempt's wait once its
                    // TaskCompletionSource re-occupies the same dictionary slot.
                    request.MessageId = Guid.NewGuid();
                }

                try
                {
                    return await SendRequestAttemptAsync(request, deliveryMode, methodName);
                }
                catch (TimeoutException) when (attempt < maxAttempts)
                {
                    _logger.LogWarning(
                        "Request {MessageId} ({MethodName}) timed out on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs}ms",
                        request.MessageId, methodName, attempt, maxAttempts, _clientOptions.RetryDelayMs);
                    await Task.Delay(_clientOptions.RetryDelayMs);
                }
            }
        }

        private async Task<Protocol.RpcResponse> SendRequestAttemptAsync(Protocol.RpcRequest request, RpcDeliveryMode deliveryMode, string methodName)
        {
            EnsureConnected();

            using var activity = RpcClientTelemetry.StartActivityIfEnabled(RpcClientTelemetry.RequestActivity);
            activity?.SetTag("request.id", request.MessageId.ToString());
            activity?.SetTag("grain.id", request.GrainId.ToString());
            activity?.SetTag("method.name", methodName);

            var stopwatch = Stopwatch.StartNew();
            
            // Get the appropriate connection for this request
            var connection = _connectionManager.GetConnectionForRequest(request);
            if (connection == null)
            {
                throw new InvalidOperationException("No suitable connection found for request");
            }

            activity?.SetTag("server.id", connection.ServerId);

            ThrowIfConnectionNotUsable(connection);

            var tcs = new TaskCompletionSource<Protocol.RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pendingRequests.TryAdd(request.MessageId, new PendingRequest(tcs, connection.ServerId)))
            {
                throw new InvalidOperationException($"Duplicate request ID: {request.MessageId}");
            }

            // Re-check after registering: a loss detected between the check above and the
            // registration has already swept the pending set, so this entry would be orphaned
            // until its timeout. Registering first, then re-checking, closes that window.
            if (GetConnectionState(connection.ServerId) != RpcConnectionState.Connected)
            {
                _pendingRequests.TryRemove(request.MessageId, out _);
                ObserveAbandonedRequest(tcs);
                throw new RpcConnectionLostException(connection.ServerId, connection.Endpoint,
                    $"Connection to RPC server {connection.ServerId} at {connection.Endpoint} was lost; the request was not sent.");
            }

            RpcClientTelemetry.RecordPendingRequest(true);

            try
            {
                // Serialize and send the request
                var messageSerializer = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
                var data = messageSerializer.SerializeMessage(request);
                
                RpcClientTelemetry.MessageSize.Record(data.Length, new KeyValuePair<string, object?>("direction", "outbound"));
                
                _logger.LogTrace("RPC Client: Sending request {MessageId} to server {ServerId}, data size: {DataSize} bytes", 
                    request.MessageId, connection.ServerId, data.Length);
                    
                RpcClientTelemetry.RequestsSent.Add(1,
                    new KeyValuePair<string, object?>("grain.id", request.GrainId.ToString()),
                    new KeyValuePair<string, object?>("method.name", methodName),
                    new KeyValuePair<string, object?>("server.id", connection.ServerId));
                    
                await connection.SendAsync(data, deliveryMode, CancellationToken.None);

                // Wait for response with timeout
                using (var cts = new CancellationTokenSource(request.TimeoutMs))
                {
                    var response = await tcs.Task.WaitAsync(cts.Token);
                    
                    stopwatch.Stop();
                    RpcClientTelemetry.RecordRequest(request.GrainId.Type.ToString() ?? "unknown", methodName, stopwatch.Elapsed.TotalMilliseconds, response.Success);
                    
                    return response;
                }
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                _pendingRequests.TryRemove(request.MessageId, out _);
                ObserveAbandonedRequest(tcs);
                _logger.LogTrace("Request {MessageId} timed out after {TimeoutMs}ms", request.MessageId, request.TimeoutMs);

                RpcClientTelemetry.RecordRequest(request.GrainId.Type.ToString() ?? "unknown", methodName, stopwatch.Elapsed.TotalMilliseconds, false, true);

                throw new TimeoutException($"RPC request {request.MessageId} timed out after {request.TimeoutMs}ms");
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _pendingRequests.TryRemove(request.MessageId, out _);
                ObserveAbandonedRequest(tcs);
                _logger.LogError(ex, "Error in SendRequestAsync for request {MessageId}", request.MessageId);

                RpcClientTelemetry.RecordRequest(request.GrainId.Type.ToString() ?? "unknown", methodName, stopwatch.Elapsed.TotalMilliseconds, false, false, ex.GetType().Name);

                // A send that raced loss detection surfaces as a transport error (e.g.
                // "Not connected to server."). Translate it to the typed fail-fast exception
                // when the connection is in fact no longer usable.
                if (ex is not RpcConnectionLostException
                    && GetConnectionState(connection.ServerId) != RpcConnectionState.Connected)
                {
                    throw new RpcConnectionLostException(connection.ServerId, connection.Endpoint,
                        $"Connection to RPC server {connection.ServerId} at {connection.Endpoint} was lost while sending the request.", ex);
                }

                throw;
            }
            finally
            {
                RpcClientTelemetry.RecordPendingRequest(false);
            }
        }

        public async Task WaitForManifestAsync(TimeSpan timeout = default)
        {
            EnsureServicesResolved();
            var manifestProvider = _manifestProvider as MultiServerManifestProvider;
            if (manifestProvider == null) 
            {
                _logger.LogWarning("Manifest provider is not MultiServerManifestProvider, cannot wait for manifest");
                return;
            }
            
            timeout = timeout == default ? TimeSpan.FromSeconds(10) : timeout;
            var cts = new CancellationTokenSource(timeout);
            var startTime = Stopwatch.StartNew();
            
            _logger.LogInformation("Waiting for manifest to be populated (timeout: {Timeout})", timeout);
            
            try
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    var manifest = manifestProvider.Current;
                    if (manifest?.AllGrainManifests.Any(m => m.Grains.Count > 0) == true)
                    {
                        _logger.LogInformation("Manifest ready after {ElapsedMs}ms - {GrainCount} grains, {InterfaceCount} interfaces",
                            startTime.ElapsedMilliseconds,
                            manifest.AllGrainManifests.Sum(m => m.Grains.Count),
                            manifest.AllGrainManifests.Sum(m => m.Interfaces.Count));
                        return;
                    }
                    
                    await Task.Delay(50, cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Timeout reached
            }
            
            throw new TimeoutException($"Manifest not populated within {timeout}. Ensure at least one RPC server is running and accessible.");
        }

        /// <summary>
        /// Invokes a grain method by serializing its Orleans generated invokable and sending
        /// it to the appropriate server. Returns the deserialized Orleans <see cref="Response"/>,
        /// which carries either the typed result or the grain's exception.
        /// </summary>
        internal async Task<Response> InvokeAsync(
            GrainId grainId,
            GrainInterfaceType interfaceType,
            IInvokable invokable,
            int? targetZoneId,
            bool isOneWay = false)
        {
            var methodName = invokable.GetMethodName();
            var deliveryMode = RpcDeliveryModeResolver.Resolve(invokable.GetMethod());

            // One isolated session per message: value-oriented serialization across
            // independent client/server runtimes.
            var payload = _sessionFactory.SerializeWithIsolatedSession<object>(_serializer, invokable);
            var timeout = invokable.GetDefaultResponseTimeout() ?? TimeSpan.FromMilliseconds(_clientOptions.RequestTimeoutMs);

            var request = new Protocol.RpcRequest
            {
                MessageId = Guid.NewGuid(),
                GrainId = grainId,
                InterfaceType = interfaceType,
                InvokablePayload = payload,
                TimeoutMs = (int)timeout.TotalMilliseconds,
                TargetZoneId = targetZoneId,
                IsOneWay = isOneWay
            };

            _logger.LogTrace("Sending RPC request {MessageId} for grain {GrainId} method {MethodName}, payload {PayloadSize} bytes, delivery mode {DeliveryMode}",
                request.MessageId, grainId, methodName, payload.Length, deliveryMode);

            if (isOneWay)
            {
                await SendOneWayRequestAsync(request, deliveryMode, methodName);
                return Response.Completed;
            }

            var response = await SendRequestAsync(request, deliveryMode, methodName);

            if (!response.Success)
            {
                // Transport-level failure (authorization denial, server-side deserialization
                // failure, activation failure): no grain Response object exists.
                throw new InvalidOperationException(
                    $"RPC call to {interfaceType}.{methodName} on grain {grainId} failed: {response.ErrorMessage}");
            }

            if (response.Payload == null || response.Payload.Length == 0)
            {
                return Response.Completed;
            }

            return _sessionFactory.DeserializeWithIsolatedSession<Response>(_serializer, response.Payload);
        }

        private async Task SendOneWayRequestAsync(
            Protocol.RpcRequest request,
            RpcDeliveryMode deliveryMode,
            string methodName)
        {
            EnsureConnected();
            var connection = _connectionManager.GetConnectionForRequest(request)
                ?? throw new InvalidOperationException("No suitable connection found for one-way request");
            ThrowIfConnectionNotUsable(connection);

            var messageSerializer = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>();
            var data = messageSerializer.SerializeMessage(request);
            _logger.LogTrace(
                "Sending one-way RPC request {MessageId} ({MethodName}) to {ServerId}",
                request.MessageId,
                methodName,
                connection.ServerId);
            await connection.SendAsync(data, deliveryMode, CancellationToken.None);
        }

        public void Dispose()
        {
            _stopping = true;
            _stoppingCts.Cancel();
            _observerDirectory?.StopAsync().GetAwaiter().GetResult();
            // Same ordering as StopAsync (usually a no-op after it): let loss handlers unwind
            // before disposing the connection manager they may still be touching.
            WaitForLossHandlingTasksAsync(TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
            DisconnectAllAsync().GetAwaiter().GetResult();
            _connectionManager?.Dispose();
        }

        internal void SendObserverDeregistration(GrainId observerId)
        {
            var registration = new Protocol.RpcObserverRegistration
            {
                ObserverIds = new[] { observerId },
                Remove = true
            };
            var data = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>().SerializeMessage(registration);

            foreach (var connection in _connectionManager.GetAllConnections().Values)
            {
                if (!_validatedHandshakes.TryGetValue(connection.ServerId, out var validatedConnection)
                    || !ReferenceEquals(validatedConnection, connection))
                {
                    continue;
                }

                SendObserverDeregistration(connection, observerId, data);
            }
        }

        private void ReconcileHandshakeObserverSnapshot(RpcConnection? connection)
        {
            if (connection is null || !_handshakeObserverSnapshots.TryRemove(connection, out var replayedIds))
            {
                return;
            }

            var liveIds = GetObserverDirectory().GetLiveObserverIds().ToHashSet();
            foreach (var staleId in replayedIds.Where(id => !liveIds.Contains(id)))
            {
                var registration = new Protocol.RpcObserverRegistration
                {
                    ObserverIds = new[] { staleId },
                    Remove = true
                };
                var data = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>().SerializeMessage(registration);
                SendObserverDeregistration(connection, staleId, data);
            }
        }

        private void SendObserverDeregistration(RpcConnection connection, GrainId observerId, byte[] data)
        {
            _ = ObserveObserverControlSendAsync(
                connection.SendAsync(data, RpcDeliveryMode.ReliableOrdered, CancellationToken.None),
                "deregistration",
                observerId,
                connection.ServerId);
        }

        private RpcObserverDirectory GetObserverDirectory()
            => _observerDirectory ??= _serviceProvider.GetRequiredService<RpcObserverDirectory>();

        internal void AttachObserverDirectory(RpcObserverDirectory observerDirectory)
            => _observerDirectory ??= observerDirectory;

        private void HandleObserverRequest(Protocol.RpcObserverRequest request, RpcConnection? sourceConnection)
        {
            IInvokable? invokable = null;
            string? rejection = null;
            var rejectionKind = Protocol.RpcObserverRejectionKind.InvalidInvokable;
            var serverId = sourceConnection?.ServerId ?? "unknown";

            if (sourceConnection is null
                || !_validatedHandshakes.TryGetValue(serverId, out var validatedConnection)
                || !ReferenceEquals(validatedConnection, sourceConnection))
            {
                rejectionKind = Protocol.RpcObserverRejectionKind.ConnectionNotValidated;
                rejection = $"Observer callback {request.MessageId} arrived before handshake validation for server '{serverId}'.";
            }
            else if (!GetObserverDirectory().TryGet(request.ObserverId, out var entry, out rejection))
            {
                rejectionKind = Protocol.RpcObserverRejectionKind.UnknownTarget;
                // The directory supplied the exact rejection reason.
            }
            else if (!entry!.InterfaceType.Equals(request.InterfaceType))
            {
                rejectionKind = Protocol.RpcObserverRejectionKind.InterfaceMismatch;
                rejection = $"Observer callback {request.MessageId} named interface '{request.InterfaceType}', but object {request.ObserverId} is registered as '{entry.InterfaceType}'.";
            }
            else
            {
                try
                {
                    var value = _sessionFactory.DeserializeWithIsolatedSession<object>(_serializer, request.InvokablePayload);
                    if (value is not IInvokable candidate)
                    {
                        rejection = $"Observer callback {request.MessageId} payload is not an Orleans invokable (got {value?.GetType().FullName ?? "null"}).";
                    }
                    else
                    {
                        invokable = candidate;
                        var method = invokable.GetMethod();
                        var invokableInterface = invokable.GetInterfaceType();
                        var responseExpected = method is not null
                            && method.ReturnType != typeof(void)
                            && invokable is IRequest observerRequest
                            && (observerRequest.Options & InvokeMethodOptions.OneWay) == 0;
                        if (invokableInterface != entry.ObserverInterface
                            || !typeof(IGrainObserver).IsAssignableFrom(invokableInterface)
                            || method is null
                            || !RpcObserverDirectory.IsSupportedObserverReturnType(method.ReturnType)
                            || invokable is not IRequest
                            || request.ResponseExpected != responseExpected
                            || !entry.IsAllowedInvokable(invokable, method))
                        {
                            rejection = $"Observer callback {request.MessageId} invokable '{invokable.GetType().FullName}' does not exactly match registered observer interface '{entry.ObserverInterface.FullName}' and response expectation.";
                        }
                        else if (entry.TryEnqueue(
                                invokable,
                                (kind, reason) => SendObserverFailure(
                                    sourceConnection,
                                    request,
                                    kind,
                                    reason),
                                responseExpected
                                    ? response => SendObserverResponseAsync(sourceConnection, request.MessageId, response)
                                    : null) is var enqueueResult
                            && enqueueResult != RpcObserverDirectory.Entry.ObserverEnqueueResult.Accepted)
                        {
                            rejectionKind = enqueueResult == RpcObserverDirectory.Entry.ObserverEnqueueResult.Stopped
                                ? Protocol.RpcObserverRejectionKind.ClientStopped
                                : Protocol.RpcObserverRejectionKind.Overloaded;
                            rejection = $"Observer callback queue for {request.ObserverId} is stopped or full (limit {_clientOptions.MaxPendingObserverCallbacks}).";
                        }
                        else
                        {
                            // Queue owns and disposes the invokable from here.
                            invokable = null;
                        }
                    }
                }
                catch (Exception exception)
                {
                    rejection = $"Observer callback {request.MessageId} could not be validated: {exception.Message}";
                    _logger.LogError(exception, "Failed to deserialize or validate observer callback {MessageId} for {ObserverId}", request.MessageId, request.ObserverId);
                }
            }

            invokable?.Dispose();
            if (!string.IsNullOrEmpty(rejection))
            {
                _logger.LogError(
                    "Rejecting server-initiated observer callback {MessageId} for {ObserverId}: {Reason}",
                    request.MessageId,
                    request.ObserverId,
                    rejection);
                SendObserverRejection(sourceConnection, request.ObserverId, rejectionKind, rejection);
                if (request.ResponseExpected)
                {
                    SendObserverFailureResponse(sourceConnection, request.MessageId, rejection);
                }
            }
        }

        private void SendObserverFailure(
            RpcConnection? connection,
            Protocol.RpcObserverRequest request,
            Protocol.RpcObserverRejectionKind kind,
            string reason)
        {
            SendObserverRejection(connection, request.ObserverId, kind, reason);
            if (request.ResponseExpected)
            {
                SendObserverFailureResponse(connection, request.MessageId, reason);
            }
        }

        private async Task SendObserverResponseAsync(
            RpcConnection? connection,
            Guid requestId,
            Response response)
        {
            if (connection is null)
            {
                return;
            }

            try
            {
                var payload = _sessionFactory.SerializeWithIsolatedSession<Response>(_serializer, response);
                var message = new Protocol.RpcResponse
                {
                    RequestId = requestId,
                    Success = true,
                    Payload = payload
                };
                var data = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>().SerializeMessage(message);
                await connection.SendAsync(data, RpcDeliveryMode.ReliableOrdered, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to send observer response for callback {RequestId}", requestId);
                throw;
            }
        }

        private void SendObserverFailureResponse(RpcConnection? connection, Guid requestId, string reason)
        {
            if (connection is null)
            {
                return;
            }

            try
            {
                var message = new Protocol.RpcResponse
                {
                    RequestId = requestId,
                    Success = false,
                    ErrorMessage = reason
                };
                var data = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>().SerializeMessage(message);
                _ = ObserveObserverControlSendAsync(
                    connection.SendAsync(data, RpcDeliveryMode.ReliableOrdered, CancellationToken.None),
                    "response failure",
                    default,
                    connection.ServerId);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to initiate observer failure response for callback {RequestId}", requestId);
            }
        }

        private void SendObserverRejection(
            RpcConnection? connection,
            GrainId observerId,
            Protocol.RpcObserverRejectionKind kind,
            string reason)
        {
            if (connection is null)
            {
                return;
            }

            var serverId = connection.ServerId;

            try
            {
                var message = new Protocol.RpcObserverRejection
                {
                    ObserverId = observerId,
                    Kind = kind,
                    Reason = reason
                };
                var data = _serviceProvider.GetRequiredService<Protocol.RpcMessageSerializer>().SerializeMessage(message);
                _ = ObserveObserverControlSendAsync(
                    connection.SendAsync(data, RpcDeliveryMode.ReliableOrdered, CancellationToken.None),
                    "rejection",
                    observerId,
                    serverId);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to initiate observer rejection send for {ObserverId} to {ServerId}", observerId, serverId);
            }
        }

        private async Task ObserveObserverControlSendAsync(Task send, string operation, GrainId observerId, string serverId)
        {
            try
            {
                await send.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to send observer {Operation} for {ObserverId} to {ServerId}", operation, observerId, serverId);
            }
        }
    }
}
