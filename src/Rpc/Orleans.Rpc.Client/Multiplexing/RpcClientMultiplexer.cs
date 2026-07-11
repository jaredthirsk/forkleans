using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Granville.Rpc.Multiplexing.Strategies;

namespace Granville.Rpc.Multiplexing
{
    /// <summary>
    /// Manages multiple RPC client connections and routes grain requests to appropriate servers.
    /// </summary>
    public sealed class RpcClientMultiplexer : IRpcClientMultiplexer
    {
        private readonly ILogger<RpcClientMultiplexer> _logger;
        private IGrainRoutingStrategy _routingStrategy;
        private readonly RpcClientMultiplexerOptions _options;
        private readonly ConcurrentDictionary<string, RpcClientConnection> _connections;
        private readonly SemaphoreSlim _connectionLock;
        private IRoutingContext _routingContext;
        private readonly Timer _healthCheckTimer;
        private bool _disposed;

        public event EventHandler<ServerHealthChangedEventArgs> ServerHealthChanged;

        /// <remarks>
        /// Takes no <see cref="IServiceProvider"/>: each per-server connection builds its own client
        /// host and container, configured by <see cref="RpcClientMultiplexerOptions.ConfigureClient"/>.
        /// The consuming application's container is deliberately not consulted — it need not have an
        /// RPC client registered at all.
        /// </remarks>
        public RpcClientMultiplexer(
            RpcClientMultiplexerOptions options,
            ILogger<RpcClientMultiplexer> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _options = options ?? throw new ArgumentNullException(nameof(options));

            // ConfigureClient is what selects the transport for each per-server client, and the RPC
            // client stack registers no default one. Check it here rather than at first connect:
            // both registration paths report connection failures as a log line only (EagerConnect
            // swallows, RegisterServer is fire-and-forget), so a misconfiguration caught later
            // surfaces as an unrelated "server is not connected yet" error at the first GetGrain.
            if (_options.ConfigureClient is null)
            {
                throw new ArgumentException(
                    "RpcClientMultiplexerOptions.ConfigureClient is not set, so the multiplexer cannot build a " +
                    "client for any server: the RPC client stack registers no default transport. Set it when " +
                    "registering the multiplexer, e.g. options.ConfigureClient = rpc => rpc.UseLiteNetLib();",
                    nameof(options));
            }

            _routingStrategy = new DefaultRoutingStrategy(_logger); // Default strategy
            _connections = new ConcurrentDictionary<string, RpcClientConnection>();
            _connectionLock = new SemaphoreSlim(1, 1);
            _routingContext = new RoutingContext();
            
            if (_options.EnableHealthChecks)
            {
                _healthCheckTimer = new Timer(
                    HealthCheckCallback,
                    null,
                    _options.HealthCheckInterval,
                    _options.HealthCheckInterval);
            }
        }

        public async Task<bool> RegisterServerAsync(IServerDescriptor server)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            if (server == null) throw new ArgumentNullException(nameof(server));
            
            _logger.LogInformation("Registering server {ServerId} at {HostName}:{Port}", 
                server.ServerId, server.HostName, server.Port);
            
            await _connectionLock.WaitAsync();
            try
            {
                if (_connections.ContainsKey(server.ServerId))
                {
                    _logger.LogWarning("Server {ServerId} already registered", server.ServerId);
                    return false;
                }

                var connection = new RpcClientConnection(server, _options, _logger);
                _connections[server.ServerId] = connection;
                
                // Eagerly connect if configured
                if (_options.EagerConnect)
                {
                    try
                    {
                        await connection.EnsureConnectedAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to eagerly connect to server {ServerId}", server.ServerId);
                    }
                }
                
                _logger.LogInformation("Successfully registered server {ServerId}", server.ServerId);
                return true;
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        public async Task<bool> UnregisterServerAsync(string serverId)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            if (string.IsNullOrEmpty(serverId)) throw new ArgumentNullException(nameof(serverId));
            
            _logger.LogInformation("Unregistering server {ServerId}", serverId);
            
            await _connectionLock.WaitAsync();
            try
            {
                if (_connections.TryRemove(serverId, out var connection))
                {
                    await connection.DisposeAsync();
                    _logger.LogInformation("Successfully unregistered server {ServerId}", serverId);
                    return true;
                }
                
                _logger.LogWarning("Server {ServerId} not found in registry", serverId);
                return false;
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        public IReadOnlyDictionary<string, IServerDescriptor> GetRegisteredServers()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            return _connections.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.ServerDescriptor);
        }

        public TGrainInterface GetGrain<TGrainInterface>(string primaryKey, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithStringKey
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var grainInterface = typeof(TGrainInterface);
            _logger.LogDebug("GetGrain<{Interface}>({Key}) called", grainInterface.Name, primaryKey);
            
            // Select server using routing strategy
            var serverId = SelectServerForGrain(grainInterface, primaryKey);
            
            // Get client and create grain reference
            var client = GetRpcClient(serverId);
            return client.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);
        }

        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithGuidKey
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var grainInterface = typeof(TGrainInterface);
            var serverId = SelectServerForGrain(grainInterface, primaryKey.ToString());
            var client = GetRpcClient(serverId);
            return client.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);
        }

        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithIntegerKey
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var grainInterface = typeof(TGrainInterface);
            var serverId = SelectServerForGrain(grainInterface, primaryKey.ToString());
            var client = GetRpcClient(serverId);
            return client.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);
        }

        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string keyExtension, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithGuidCompoundKey
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var grainInterface = typeof(TGrainInterface);
            var serverId = SelectServerForGrain(grainInterface, $"{primaryKey}+{keyExtension}");
            var client = GetRpcClient(serverId);
            return client.GetGrain<TGrainInterface>(primaryKey, keyExtension, grainClassNamePrefix);
        }

        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string keyExtension, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithIntegerCompoundKey
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var grainInterface = typeof(TGrainInterface);
            var serverId = SelectServerForGrain(grainInterface, $"{primaryKey}+{keyExtension}");
            var client = GetRpcClient(serverId);
            return client.GetGrain<TGrainInterface>(primaryKey, keyExtension, grainClassNamePrefix);
        }

        public TGrainInterface GetGrain<TGrainInterface>(GrainId grainId) 
            where TGrainInterface : IAddressable
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var grainInterface = typeof(TGrainInterface);
            var serverId = SelectServerForGrain(grainInterface, grainId.ToString());
            var client = GetRpcClient(serverId);
            return client.GetGrain<TGrainInterface>(grainId);
        }

        public IAddressable GetGrain(GrainId grainId)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var serverId = SelectServerForGrain(typeof(IAddressable), grainId.ToString());
            var client = GetRpcClient(serverId);
            return client.GetGrain(grainId);
        }

        public IAddressable GetGrain(GrainId grainId, GrainInterfaceType interfaceType)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var serverId = SelectServerForGrain(typeof(IAddressable), grainId.ToString());
            var client = GetRpcClient(serverId);
            return client.GetGrain(grainId, interfaceType);
        }

        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var serverId = SelectServerForGrain(grainInterfaceType, grainPrimaryKey.ToString());
            var client = GetRpcClient(serverId);
            return client.GetGrain(grainInterfaceType, grainPrimaryKey);
        }

        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var serverId = SelectServerForGrain(grainInterfaceType, grainPrimaryKey.ToString());
            var client = GetRpcClient(serverId);
            return client.GetGrain(grainInterfaceType, grainPrimaryKey);
        }

        public IGrain GetGrain(Type grainInterfaceType, string grainPrimaryKey)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var serverId = SelectServerForGrain(grainInterfaceType, grainPrimaryKey);
            var client = GetRpcClient(serverId);
            return client.GetGrain(grainInterfaceType, grainPrimaryKey);
        }

        public void SetRoutingContext(IRoutingContext context)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            _routingContext = context ?? throw new ArgumentNullException(nameof(context));
            
            _logger.LogDebug("Routing context updated with properties: {Properties}",
                string.Join(", ", context.GetPropertyKeys()));
        }

        public IRoutingContext GetRoutingContext()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            return _routingContext;
        }

        public async Task<Dictionary<string, ServerHealthStatus>> GetServerHealthAsync()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));
            
            var results = new Dictionary<string, ServerHealthStatus>();
            
            foreach (var kvp in _connections)
            {
                try
                {
                    var health = await kvp.Value.CheckHealthAsync();
                    results[kvp.Key] = health;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to check health for server {ServerId}", kvp.Key);
                    results[kvp.Key] = ServerHealthStatus.Unknown;
                }
            }
            
            return results;
        }

        private async Task<string> SelectServerForGrainAsync(Type grainInterface, string grainKey)
        {
            var servers = GetRegisteredServers();
            if (servers.Count == 0)
            {
                throw new InvalidOperationException("No servers registered with multiplexer");
            }

            var serverId = await _routingStrategy.SelectServerAsync(
                grainInterface,
                grainKey,
                servers,
                _routingContext);

            if (string.IsNullOrEmpty(serverId))
            {
                throw new InvalidOperationException(
                    $"No suitable server found for grain {grainInterface.Name} with key {grainKey}");
            }

            _logger.LogDebug("Selected server {ServerId} for grain {Interface}:{Key}",
                serverId, grainInterface.Name, grainKey);

            return serverId;
        }

        /// <summary>
        /// Synchronous server selection for the synchronous GetGrain overloads. Never blocks on
        /// real asynchronous work: built-in routing strategies always complete synchronously
        /// (they wrap plain in-memory lookups in Task.FromResult), so this only ever awaits an
        /// already-completed task. A custom <see cref="IGrainRoutingStrategy"/> that genuinely
        /// needs to do async work is not supported by the synchronous GetGrain API — callers in
        /// that situation must use <see cref="GetGrainAsync{TGrainInterface}(GrainId)"/> instead.
        /// </summary>
        private string SelectServerForGrain(Type grainInterface, string grainKey)
        {
            var task = SelectServerForGrainAsync(grainInterface, grainKey);
            if (!task.IsCompleted)
            {
                throw new InvalidOperationException(
                    $"Routing strategy {_routingStrategy.GetType().Name} did not resolve synchronously for grain " +
                    $"{grainInterface.Name}:{grainKey}. The synchronous GetGrain API cannot block on asynchronous " +
                    "routing work; use GetGrainAsync instead.");
            }

            return task.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Synchronous client lookup for the synchronous GetGrain overloads. Never blocks on
        /// connection establishment (real network I/O) — callers that have not eagerly connected
        /// or explicitly connected the target server must use the async grain APIs instead.
        /// </summary>
        private IRpcClient GetRpcClient(string serverId)
        {
            if (!_connections.TryGetValue(serverId, out var connection))
            {
                throw new InvalidOperationException($"Server {serverId} not found in connection pool");
            }

            if (!connection.TryGetClient(out var client))
            {
                throw new InvalidOperationException(
                    $"Server {serverId} is not connected yet. Register it with EagerConnect enabled, call " +
                    "EnsureConnectedAsync first, or use the async grain APIs instead of the synchronous GetGrain " +
                    "overloads, which never block a thread on connection establishment.");
            }

            return client;
        }

        private async Task<IRpcClient> GetRpcClientAsync(string serverId)
        {
            if (!_connections.TryGetValue(serverId, out var connection))
            {
                throw new InvalidOperationException($"Server {serverId} not found in connection pool");
            }

            return await connection.GetClientAsync();
        }

        /// <summary>
        /// Async equivalent of <see cref="GetGrain{TGrainInterface}(GrainId)"/> that awaits both
        /// routing and connection establishment instead of ever blocking a thread on them.
        /// </summary>
        public async Task<TGrainInterface> GetGrainAsync<TGrainInterface>(GrainId grainId)
            where TGrainInterface : IAddressable
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));

            var grainInterface = typeof(TGrainInterface);
            var serverId = await SelectServerForGrainAsync(grainInterface, grainId.ToString());
            var client = await GetRpcClientAsync(serverId);
            return client.GetGrain<TGrainInterface>(grainId);
        }

        /// <inheritdoc />
        public async Task<TGrainInterface> GetGrainAsync<TGrainInterface>(string primaryKey, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithStringKey
        {
            var client = await GetClientForGrainAsync(typeof(TGrainInterface), primaryKey);
            return client.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);
        }

        /// <inheritdoc />
        public async Task<TGrainInterface> GetGrainAsync<TGrainInterface>(Guid primaryKey, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithGuidKey
        {
            var client = await GetClientForGrainAsync(typeof(TGrainInterface), primaryKey.ToString());
            return client.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);
        }

        /// <inheritdoc />
        public async Task<TGrainInterface> GetGrainAsync<TGrainInterface>(long primaryKey, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithIntegerKey
        {
            var client = await GetClientForGrainAsync(typeof(TGrainInterface), primaryKey.ToString());
            return client.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);
        }

        /// <inheritdoc />
        public async Task<TGrainInterface> GetGrainAsync<TGrainInterface>(Guid primaryKey, string keyExtension, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithGuidCompoundKey
        {
            var client = await GetClientForGrainAsync(typeof(TGrainInterface), $"{primaryKey}+{keyExtension}");
            return client.GetGrain<TGrainInterface>(primaryKey, keyExtension, grainClassNamePrefix);
        }

        /// <inheritdoc />
        public async Task<TGrainInterface> GetGrainAsync<TGrainInterface>(long primaryKey, string keyExtension, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithIntegerCompoundKey
        {
            var client = await GetClientForGrainAsync(typeof(TGrainInterface), $"{primaryKey}+{keyExtension}");
            return client.GetGrain<TGrainInterface>(primaryKey, keyExtension, grainClassNamePrefix);
        }

        /// <inheritdoc />
        public async Task<IAddressable> GetGrainAsync(GrainId grainId)
        {
            var client = await GetClientForGrainAsync(typeof(IAddressable), grainId.ToString());
            return client.GetGrain(grainId);
        }

        /// <inheritdoc />
        public async Task<IAddressable> GetGrainAsync(GrainId grainId, GrainInterfaceType interfaceType)
        {
            var client = await GetClientForGrainAsync(typeof(IAddressable), grainId.ToString());
            return client.GetGrain(grainId, interfaceType);
        }

        /// <inheritdoc />
        public async Task<IGrain> GetGrainAsync(Type grainInterfaceType, Guid grainPrimaryKey)
        {
            var client = await GetClientForGrainAsync(grainInterfaceType, grainPrimaryKey.ToString());
            return client.GetGrain(grainInterfaceType, grainPrimaryKey);
        }

        /// <inheritdoc />
        public async Task<IGrain> GetGrainAsync(Type grainInterfaceType, long grainPrimaryKey)
        {
            var client = await GetClientForGrainAsync(grainInterfaceType, grainPrimaryKey.ToString());
            return client.GetGrain(grainInterfaceType, grainPrimaryKey);
        }

        /// <inheritdoc />
        public async Task<IGrain> GetGrainAsync(Type grainInterfaceType, string grainPrimaryKey)
        {
            var client = await GetClientForGrainAsync(grainInterfaceType, grainPrimaryKey);
            return client.GetGrain(grainInterfaceType, grainPrimaryKey);
        }

        /// <summary>
        /// Routes to a server and awaits its connection without ever blocking a thread. Shared by
        /// the GetGrainAsync overloads.
        /// </summary>
        private async Task<IRpcClient> GetClientForGrainAsync(Type grainInterface, string grainKey)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(RpcClientMultiplexer));

            var serverId = await SelectServerForGrainAsync(grainInterface, grainKey);
            return await GetRpcClientAsync(serverId);
        }

        private async void HealthCheckCallback(object state)
        {
            if (_disposed) return;
            
            try
            {
                foreach (var connection in _connections.Values)
                {
                    try
                    {
                        var oldStatus = connection.ServerDescriptor.HealthStatus;
                        var newStatus = await connection.CheckHealthAsync();
                        
                        if (oldStatus != newStatus)
                        {
                            _logger.LogInformation("Server {ServerId} health changed from {OldStatus} to {NewStatus}",
                                connection.ServerDescriptor.ServerId, oldStatus, newStatus);
                            
                            ServerHealthChanged?.Invoke(this, new ServerHealthChangedEventArgs
                            {
                                ServerId = connection.ServerDescriptor.ServerId,
                                OldStatus = oldStatus,
                                NewStatus = newStatus
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Health check failed for server {ServerId}", 
                            connection.ServerDescriptor.ServerId);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in health check timer callback");
            }
        }

        public void SetRoutingStrategy(IGrainRoutingStrategy routingStrategy)
        {
            _routingStrategy = routingStrategy ?? throw new ArgumentNullException(nameof(routingStrategy));
            _logger.LogInformation("Routing strategy set to {StrategyType}", routingStrategy.GetType().Name);
        }

        public void RegisterServer(IServerDescriptor serverDescriptor)
        {
            if (serverDescriptor == null) throw new ArgumentNullException(nameof(serverDescriptor));
            
            var connection = new RpcClientConnection(serverDescriptor, _options, _logger);
            
            if (_connections.TryAdd(serverDescriptor.ServerId, connection))
            {
                _logger.LogInformation("Registered server {ServerId} at {HostName}:{Port}",
                    serverDescriptor.ServerId, serverDescriptor.HostName, serverDescriptor.Port);
                
                if (_options.EagerConnect)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await connection.EnsureConnectedAsync();
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to eagerly connect to server {ServerId}", serverDescriptor.ServerId);
                        }
                    });
                }
            }
            else
            {
                _logger.LogWarning("Server {ServerId} is already registered", serverDescriptor.ServerId);
            }
        }

        public bool IsServerRegistered(string serverId)
        {
            return _connections.ContainsKey(serverId);
        }

        /// <summary>
        /// Synchronous disposal. Blocks the calling thread until every connection's host has
        /// stopped; prefer <see cref="DisposeAsync"/>, which does not.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;

            DisposeCore();

            var disposeTasks = _connections.Values.Select(c => c.DisposeAsync().AsTask()).ToArray();
            Task.WaitAll(disposeTasks);

            _connections.Clear();
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;

            DisposeCore();

            foreach (var connection in _connections.Values)
            {
                await connection.DisposeAsync();
            }

            _connections.Clear();
        }

        private void DisposeCore()
        {
            _disposed = true;
            _healthCheckTimer?.Dispose();
            _connectionLock?.Dispose();
        }
    }
}