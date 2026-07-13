using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Granville.Rpc;
using Granville.Rpc.Configuration;
using Granville.Rpc.Hosting;
using Granville.Rpc.Security;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Transport.Ruffles;
using Granville.Rpc.Zones;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Serialization;
using Shooter.Shared.Models;
using Shooter.Shared.RpcInterfaces;

namespace Shooter.Client.Common;

/// <summary>
/// Shooter's application-level RPC client. Connection recovery and per-server health are owned
/// by Granville RPC; this service owns player registration, observer subscriptions and zone UX.
/// </summary>
public sealed class GranvilleRpcGameClientService : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);
    private readonly ILogger<GranvilleRpcGameClientService> _logger;
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _subscription = new(1, 1);
    private readonly GamePhaseSynchronizer _gamePhase = new();
    private readonly Dictionary<string, ResolvedActionServer> _serversByZone = new();
    private readonly Dictionary<string, string> _frameworkServerIdsByEndpoint = new();

    private IHost? _rpcHost;
    private IRpcClient? _rpcClient;
    private IGameGranule? _gameGranule;
    private GameObserver? _observer;
    private IGameObserver? _observerReference;
    private GameClientPollingLoop? _polling;
    private ZoneTransitionCoordinator? _transitionCoordinator;
    private ZoneTransitionPolicy? _transitionPolicy;
    private ShooterZoneDetectionStrategy? _zoneStrategy;
    private NetworkStatisticsTracker? _clientNetworkTracker;
    private CancellationTokenSource? _connectionLifetime;
    private long _lastSequenceNumber = -1;
    private Dictionary<string, List<EntityState>> _cachedAdjacentEntities = new();
    private NetworkStatistics? _latestNetworkStats;
    private GridSquare? _currentZone;
    private bool _disposed;

    public event Action<WorldState>? WorldStateUpdated;
    public event Action<string>? ServerChanged;
    public event Action<List<GridSquare>>? AvailableZonesUpdated;
    public event Action<Dictionary<string, (bool isConnected, bool isNeighbor, bool isConnecting)>>? PreEstablishedConnectionsUpdated;
    public event Action<ZoneStatistics>? ZoneStatsUpdated;
    public event Action<ScoutAlert>? ScoutAlertReceived;
    public event Action<VictoryPauseMessage>? VictoryPauseReceived;
    public event Action<GameOverMessage>? GameOverReceived;
    public event Action<GridSquare?, Vector2, bool>? OneWayBoundaryStateChanged;
    public event Action? GameRestartedReceived;
    public event Action<ChatMessage>? ChatMessageReceived;
    public event Action<NetworkStatistics>? NetworkStatsUpdated;

    public bool IsConnected { get; private set; }
    public bool IsTransitioning => _transitionCoordinator?.IsTransitioning == true;
    public string? PlayerId { get; private set; }
    public string? PlayerName { get; private set; }
    public string? CurrentServerId { get; private set; }
    public string? TransportType { get; private set; }
    public GridSquare? CurrentGridSquare => _currentZone;
    public bool IsBlockedFromPreviousZone => _transitionPolicy?.IsBlocked == true;
    public GridSquare? BlockedZone => _transitionPolicy?.BlockedZone;
    public Vector2 BlockedBoundaryNormal => _transitionPolicy?.BoundaryNormal ?? Vector2.Zero;
    public string? SessionKey { get; private set; }
    public DateTime? SessionExpiresAt { get; private set; }
    public bool HasValidSession => !string.IsNullOrEmpty(SessionKey) && SessionExpiresAt > DateTime.UtcNow;

    public GranvilleRpcGameClientService(
        ILogger<GranvilleRpcGameClientService> logger,
        HttpClient httpClient,
        IConfiguration configuration,
        ILoggerFactory loggerFactory)
    {
        _logger = logger;
        _httpClient = httpClient;
        _configuration = configuration;
        _loggerFactory = loggerFactory;
    }

    public async Task<bool> ConnectAsync(string playerName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _lifecycle.WaitAsync();
        try
        {
            if (IsConnected)
            {
                return true;
            }

            var registration = await RegisterWithHttpAsync(playerName);
            if (registration?.ActionServer is null || string.IsNullOrWhiteSpace(registration.PlayerInfo?.PlayerId))
            {
                return false;
            }

            PlayerId = registration.PlayerInfo.PlayerId;
            PlayerName = registration.PlayerInfo.Name;
            CurrentServerId = registration.ActionServer.ServerId;
            _currentZone = registration.ActionServer.AssignedSquare;
            SessionKey = registration.SessionKey;
            SessionExpiresAt = registration.SessionExpiresAt;
            _connectionLifetime = new CancellationTokenSource();
            _zoneStrategy = new ShooterZoneDetectionStrategy(_currentZone);
            _transitionPolicy = new ZoneTransitionPolicy(_currentZone);
            _transitionPolicy.BoundaryStateChanged += OnBoundaryStateChanged;
            _transitionCoordinator = new ZoneTransitionCoordinator(
                _loggerFactory.CreateLogger<ZoneTransitionCoordinator>());
            _clientNetworkTracker = new NetworkStatisticsTracker(PlayerId);

            var servers = await GetActionServersAsync(_connectionLifetime.Token);
            if (servers.All(server => server.ServerId != registration.ActionServer.ServerId))
            {
                servers.Insert(0, registration.ActionServer);
            }

            var resolvedServers = await ResolveServersAsync(servers, _connectionLifetime.Token);
            var assignedServer = resolvedServers.FirstOrDefault(
                server => server.Info.ServerId == registration.ActionServer.ServerId);
            if (assignedServer is null)
            {
                _logger.LogError("The assigned ActionServer {ServerId} has no usable RPC endpoint", CurrentServerId);
                await CleanupConnectionAsync();
                return false;
            }

            IndexServers(resolvedServers);
            _rpcHost = BuildRpcHost(resolvedServers);

            try
            {
                await _rpcHost.StartAsync(_connectionLifetime.Token);
                _rpcClient = _rpcHost.Services.GetRequiredRpcClient();
                _rpcClient.ConnectionStateChanged += OnConnectionStateChanged;
                await _rpcClient.WaitForManifestAsync(TimeSpan.FromSeconds(10));
                _gameGranule = _rpcClient.GetGrain<IGameGranule>("game");

                var result = await _gameGranule.ConnectPlayer(PlayerId).WaitAsync(RequestTimeout);
                if (result != "SUCCESS")
                {
                    throw new InvalidOperationException($"ActionServer rejected player registration: {result}");
                }

                // RpcObserverDirectory deliberately holds implementations weakly. Keep the
                // application observer rooted for the lifetime of its object reference.
                _observer = new GameObserver(_loggerFactory.CreateLogger<GameObserver>(), this);
                _observerReference = _rpcClient.CreateObjectReference<IGameObserver>(_observer);
                await _gameGranule.Subscribe(_observerReference).WaitAsync(RequestTimeout);

                IsConnected = true;
                _polling = new GameClientPollingLoop(_loggerFactory.CreateLogger<GameClientPollingLoop>());
                _polling.Start("world state", TimeSpan.FromMilliseconds(33), PollWorldStateAsync);
                UpdateAvailableZones(_serversByZone.Values
                    .Select(server => server.Info.AssignedSquare)
                    .ToList());
                PublishConnectionStatuses();

                _logger.LogInformation(
                    "Player {PlayerId} connected to {ServerId} in zone ({X},{Y}) over {Transport}",
                    PlayerId,
                    CurrentServerId,
                    _currentZone.X,
                    _currentZone.Y,
                    TransportType);
                return true;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to connect player {PlayerId} to Granville RPC", PlayerId);
                await CleanupConnectionAsync();
                return false;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_gameGranule is not null && IsConnected && !string.IsNullOrEmpty(PlayerId))
            {
                try
                {
                    if (_observerReference is not null)
                    {
                        await _gameGranule.Unsubscribe(_observerReference).WaitAsync(RequestTimeout);
                    }

                    await _gameGranule.DisconnectPlayer(PlayerId).WaitAsync(RequestTimeout);
                }
                catch (Exception exception)
                {
                    _logger.LogDebug(exception, "The ActionServer was unavailable during disconnect");
                }
            }

            await CleanupConnectionAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task SendPlayerInput(Vector2 moveDirection, bool isShooting)
    {
        if (_gameGranule is null || !IsConnected || string.IsNullOrEmpty(PlayerId))
        {
            return;
        }

        var movement = IsTransitioning
            ? Vector2.Zero
            : _transitionPolicy?.ApplyMovement(moveDirection) ?? moveDirection;
        isShooting &= !IsTransitioning;
        await _gameGranule.UpdatePlayerInput(PlayerId, movement, isShooting);
    }

    public void SendPlayerInputEx(Vector2? moveDirection, Vector2? shootDirection)
    {
        if (_gameGranule is null || !IsConnected || string.IsNullOrEmpty(PlayerId))
        {
            return;
        }

        if (IsTransitioning)
        {
            moveDirection = Vector2.Zero;
            shootDirection = null;
        }
        else if (moveDirection is { } movement)
        {
            moveDirection = _transitionPolicy?.ApplyMovement(movement) ?? movement;
        }

        try
        {
            // Input methods are one-way: dispatch does not create a response waiter or timeout task.
            ObserveOneWay(_gameGranule.UpdatePlayerInputEx(PlayerId, moveDirection, shootDirection), "player input");
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Player input could not be dispatched");
        }
    }

    public async Task CheckAndHandleZoneTransition(Vector2 playerPosition)
    {
        if (_transitionPolicy is null || _currentZone is null || _connectionLifetime is null)
        {
            return;
        }

        var targetZone = _transitionPolicy.Evaluate(playerPosition);
        if (targetZone == _currentZone)
        {
            return;
        }

        await TryTransitionAsync(targetZone, _connectionLifetime.Token);
    }

    private async Task PollWorldStateAsync(CancellationToken cancellationToken)
    {
        if (_gameGranule is null || !IsConnected || IsTransitioning)
        {
            return;
        }

        WorldState worldState;
        try
        {
            worldState = await _gameGranule.GetWorldState().WaitAsync(cancellationToken);
        }
        catch (TimeoutException exception)
        {
            // Unreliable delivery can lose an individual response. The next sequential poll is
            // the retry; connection health is reported by ConnectionStateChanged.
            _logger.LogDebug(exception, "A world-state response was lost");
            return;
        }
        catch (RpcConnectionLostException)
        {
            return;
        }
        catch (RpcZoneUnavailableException)
        {
            return;
        }

        if (worldState.SequenceNumber > 0 && worldState.SequenceNumber <= _lastSequenceNumber)
        {
            return;
        }

        _lastSequenceNumber = worldState.SequenceNumber;
        SynchronizeGamePhase(worldState.Phase);
        var player = worldState.Entities.FirstOrDefault(entity => entity.EntityId == PlayerId);
        if (player is not null && _transitionPolicy is not null && _currentZone is not null)
        {
            var targetZone = _transitionPolicy.Evaluate(player.Position);
            if (targetZone != _currentZone)
            {
                await TryTransitionAsync(targetZone, cancellationToken);
                return;
            }
        }

        var adjacent = _cachedAdjacentEntities.Values.SelectMany(entities => entities);
        var entitiesById = worldState.Entities
            .Concat(adjacent)
            .GroupBy(entity => entity.EntityId)
            .Select(group => group.First())
            .ToList();
        WorldStateUpdated?.Invoke(new WorldState(
            entitiesById,
            worldState.Timestamp,
            worldState.SequenceNumber,
            worldState.Phase));
    }

    private void SynchronizeGamePhase(GamePhase phase)
    {
        // Observer events provide the detailed victory/game-over UX, but they are transient.
        // A client can change zones after the target has already published its restart event.
        // The authoritative phase in each snapshot releases any stale local pause in that case.
        if (_gamePhase.Observe(phase))
        {
            GameRestartedReceived?.Invoke();
        }
    }

    private async Task TryTransitionAsync(GridSquare targetZone, CancellationToken cancellationToken)
    {
        if (_transitionCoordinator is null)
        {
            return;
        }

        await _transitionCoordinator.TryTransitionAsync(
            targetZone,
            token => TransitionToZoneAsync(targetZone, token),
            cancellationToken);
    }

    private async Task<bool> TransitionToZoneAsync(GridSquare targetZone, CancellationToken cancellationToken)
    {
        if (_gameGranule is null || _rpcClient is null || _zoneStrategy is null ||
            _currentZone is null || string.IsNullOrEmpty(PlayerId))
        {
            return false;
        }

        // The entity can cross another boundary between the world-state sample and this
        // serialized handoff. Inputs are held at zero while transitioning; ask the authoritative
        // player grain where it settled before committing the route.
        var authoritativeServer = await GetAuthoritativePlayerServerAsync(cancellationToken);
        if (authoritativeServer is not null)
        {
            targetZone = authoritativeServer.AssignedSquare;
        }

        if (targetZone == _currentZone ||
            !_serversByZone.TryGetValue(ZoneKey(targetZone), out var targetServer))
        {
            return false;
        }

        if (GetConnectionState(targetServer) != RpcConnectionState.Connected)
        {
            _logger.LogInformation(
                "Zone ({X},{Y}) is waiting for its framework-managed RPC connection",
                targetZone.X,
                targetZone.Y);
            return false;
        }

        var previousZone = _currentZone;
        var previousServerId = CurrentServerId;
        await _subscription.WaitAsync(cancellationToken);
        try
        {
            if (_observerReference is not null)
            {
                try
                {
                    await _gameGranule.Unsubscribe(_observerReference).WaitAsync(RequestTimeout, cancellationToken);
                }
                catch (Exception exception)
                {
                    _logger.LogDebug(exception, "Previous-zone observer cleanup was best-effort");
                }
            }

            // Cross-zone simulation usually transfers the live entity before the client notices
            // the boundary. Explicitly retire any remaining registration on the old route so a
            // stale duplicate cannot linger until the ActionServer's inactivity timeout.
            try
            {
                await _gameGranule.DisconnectPlayer(PlayerId).WaitAsync(RequestTimeout, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogDebug(exception, "Previous-zone player cleanup was best-effort");
            }

            _zoneStrategy.SetCurrentZone(targetZone);
            var result = await _gameGranule.ConnectPlayer(PlayerId).WaitAsync(RequestTimeout, cancellationToken);
            if (result != "SUCCESS")
            {
                throw new InvalidOperationException($"ActionServer rejected transition: {result}");
            }

            if (_observerReference is not null)
            {
                await _gameGranule.Subscribe(_observerReference).WaitAsync(RequestTimeout, cancellationToken);
            }

            _currentZone = targetZone;
            _transitionPolicy?.CommitTransition(targetZone);
            CurrentServerId = targetServer.Info.ServerId;
            _lastSequenceNumber = -1;
            IsConnected = true;
            ServerChanged?.Invoke(CurrentServerId);
            PublishConnectionStatuses();
            _logger.LogInformation(
                "Player {PlayerId} transitioned from zone ({FromX},{FromY}) to ({ToX},{ToY})",
                PlayerId,
                previousZone.X,
                previousZone.Y,
                targetZone.X,
                targetZone.Y);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _zoneStrategy.SetCurrentZone(previousZone);
            CurrentServerId = previousServerId;
            _logger.LogWarning(
                exception,
                "Zone transition to ({X},{Y}) did not complete; the current route was restored",
                targetZone.X,
                targetZone.Y);

            if (_observerReference is not null)
            {
                try
                {
                    await _gameGranule.Subscribe(_observerReference).WaitAsync(RequestTimeout, cancellationToken);
                }
                catch (Exception restoreException)
                {
                    _logger.LogDebug(restoreException, "Could not restore the previous observer subscription");
                }
            }

            return false;
        }
        finally
        {
            _subscription.Release();
        }
    }

    private async Task<ActionServerInfo?> GetAuthoritativePlayerServerAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient
                .GetFromJsonAsync<ActionServerInfo>($"api/world/players/{PlayerId}/server", cancellationToken)
                .WaitAsync(RequestTimeout, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogDebug("No authoritative ActionServer was reported for player {PlayerId}", PlayerId);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogDebug(exception, "Authoritative ActionServer lookup failed; using the observed zone");
            return null;
        }
    }

    private void OnConnectionStateChanged(object? sender, RpcConnectionStateChangedEventArgs eventArgs)
    {
        _frameworkServerIdsByEndpoint[EndpointKey(eventArgs.Endpoint.Address.ToString(), eventArgs.Endpoint.Port)] =
            eventArgs.ServerId;
        PublishConnectionStatuses();

        if (_currentZone is null || !_serversByZone.TryGetValue(ZoneKey(_currentZone), out var currentServer) ||
            !EndpointMatches(currentServer, eventArgs.Endpoint))
        {
            return;
        }

        if (eventArgs.NewState == RpcConnectionState.Connected)
        {
            if (eventArgs.IsReconnection)
            {
                ObserveBackground(
                    RestoreRegistrationAfterReconnectAsync(currentServer, eventArgs.ServerId),
                    "restore player registration after reconnect");
            }

            return;
        }

        IsConnected = false;
        ServerChanged?.Invoke(eventArgs.NewState == RpcConnectionState.Reconnecting
            ? "Reconnecting"
            : "Connection unavailable");
    }

    private async Task RestoreRegistrationAfterReconnectAsync(ResolvedActionServer expectedServer, string frameworkServerId)
    {
        if (_gameGranule is null || _zoneStrategy is null || _observerReference is null ||
            string.IsNullOrEmpty(PlayerId) || _connectionLifetime is null)
        {
            return;
        }

        await _subscription.WaitAsync(_connectionLifetime.Token);
        try
        {
            if (_currentZone != expectedServer.Info.AssignedSquare ||
                _rpcClient?.GetConnectionState(frameworkServerId) != RpcConnectionState.Connected)
            {
                return;
            }

            _zoneStrategy.SetCurrentZone(expectedServer.Info.AssignedSquare);
            var result = await _gameGranule.ConnectPlayer(PlayerId).WaitAsync(RequestTimeout, _connectionLifetime.Token);
            if (result != "SUCCESS")
            {
                throw new InvalidOperationException($"ActionServer rejected reconnect registration: {result}");
            }

            await _gameGranule.Subscribe(_observerReference).WaitAsync(RequestTimeout, _connectionLifetime.Token);
            IsConnected = true;
            ServerChanged?.Invoke(expectedServer.Info.ServerId);
            _logger.LogInformation(
                "Restored player registration and observer subscription on {ServerId}",
                expectedServer.Info.ServerId);
        }
        catch (OperationCanceledException) when (_connectionLifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Application registration restore failed after RPC reconnection");
        }
        finally
        {
            _subscription.Release();
        }
    }

    private IHost BuildRpcHost(IReadOnlyList<ResolvedActionServer> servers)
    {
        return new HostBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.SetMinimumLevel(LogLevel.Information);
                logging.AddFilter("Granville.Rpc", LogLevel.Warning);
                logging.AddFilter("Orleans", LogLevel.Warning);
                logging.AddConsole();
                logging.AddDebug();
            })
            .UseOrleansRpcClientStandalone(rpcBuilder =>
            {
                foreach (var server in servers)
                {
                    rpcBuilder.ConnectTo(server.Host, server.Info.RpcPort);
                }

                rpcBuilder.Services.Configure<RpcClientOptions>(options =>
                {
                    options.ConnectionTimeoutMs = 5_000;
                    options.RequestTimeoutMs = 3_000;
                    options.Reconnection.MaxAttempts = -1;
                });
                rpcBuilder.Services.AddSingleton<IZoneDetectionStrategy>(_zoneStrategy!);
                rpcBuilder.Services.AddSingleton<Granville.Rpc.Telemetry.INetworkStatisticsTracker>(_clientNetworkTracker!);

                TransportType = (_configuration["RpcTransport"] ?? "litenetlib").ToLowerInvariant();
                if (TransportType == "ruffles")
                {
                    rpcBuilder.UseRuffles();
                }
                else
                {
                    TransportType = "litenetlib";
                    rpcBuilder.UseLiteNetLib().ConfigureLiteNetLib(options =>
                    {
                        options.ConnectionTimeoutMs = 5_000;
                        options.PollingIntervalMs = 15;
                    });
                }

                if (HasValidSession && !string.IsNullOrEmpty(PlayerId))
                {
                    rpcBuilder.UsePskEncryption(options =>
                    {
                        options.IsServer = false;
                        options.PskIdentity = $"player:{PlayerId}";
                        options.PskKey = Convert.FromBase64String(SessionKey!);
                        options.EnableHandshakeLogging = false;
                    });
                }
                else
                {
                    rpcBuilder.UseNoSecurity();
                }
            })
            .ConfigureServices(services => services.AddSerializer(serializer =>
            {
                serializer.AddAssembly(typeof(IGameGranule).Assembly);
                serializer.AddAssembly(typeof(Granville.Rpc.Protocol.RpcMessage).Assembly);
                serializer.AddAssembly(typeof(PlayerInfo).Assembly);
            }))
            .Build();
    }

    private async Task<PlayerRegistrationResponse?> RegisterWithHttpAsync(string playerName)
    {
        try
        {
            var response = await _httpClient.PostAsJsonAsync(
                "api/world/players/register",
                new { PlayerId = Guid.NewGuid().ToString(), Name = playerName });
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("Player registration failed with HTTP {StatusCode}", response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<PlayerRegistrationResponse>();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Player registration failed");
            return null;
        }
    }

    private async Task<List<ActionServerInfo>> GetActionServersAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<List<ActionServerInfo>>(
                "api/world/action-servers",
                cancellationToken) ?? new List<ActionServerInfo>();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not load the ActionServer list; using the assigned server only");
            return new List<ActionServerInfo>();
        }
    }

    private async Task<List<ResolvedActionServer>> ResolveServersAsync(
        IEnumerable<ActionServerInfo> servers,
        CancellationToken cancellationToken)
    {
        var results = new List<ResolvedActionServer>();
        foreach (var server in servers.Where(server => server.RpcPort > 0).DistinctBy(server => server.ServerId))
        {
            var host = await ResolveHostAsync(server.IpAddress, cancellationToken);
            results.Add(new ResolvedActionServer(server, host));
        }

        return results;
    }

    private static async Task<string> ResolveHostAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            return address.ToString();
        }

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        return addresses.FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetwork)?.ToString()
            ?? throw new InvalidOperationException($"No IPv4 address found for {host}");
    }

    private void IndexServers(IEnumerable<ResolvedActionServer> servers)
    {
        _serversByZone.Clear();
        foreach (var server in servers)
        {
            _serversByZone[ZoneKey(server.Info.AssignedSquare)] = server;
        }
    }

    private RpcConnectionState GetConnectionState(ResolvedActionServer server)
    {
        if (_rpcClient is null)
        {
            return RpcConnectionState.Closed;
        }

        var endpointKey = EndpointKey(server.Host, server.Info.RpcPort);
        if (_frameworkServerIdsByEndpoint.TryGetValue(endpointKey, out var frameworkServerId))
        {
            return _rpcClient.GetConnectionState(frameworkServerId);
        }

        return _rpcClient.GetConnectionState($"server-{server.Host}:{server.Info.RpcPort}");
    }

    private void PublishConnectionStatuses()
    {
        if (_rpcClient is null)
        {
            return;
        }

        var current = _currentZone;
        var statuses = _serversByZone.Values.ToDictionary(
            server => ZoneKey(server.Info.AssignedSquare),
            server =>
            {
                var state = GetConnectionState(server);
                var zone = server.Info.AssignedSquare;
                var isNeighbor = current is not null &&
                    Math.Abs(zone.X - current.X) <= 1 &&
                    Math.Abs(zone.Y - current.Y) <= 1 &&
                    zone != current;
                return (
                    isConnected: state == RpcConnectionState.Connected,
                    isNeighbor,
                    isConnecting: state is RpcConnectionState.Connecting or RpcConnectionState.Reconnecting);
            });
        PreEstablishedConnectionsUpdated?.Invoke(statuses);
    }

    private static bool EndpointMatches(ResolvedActionServer server, IPEndPoint endpoint) =>
        server.Info.RpcPort == endpoint.Port && server.Host == endpoint.Address.ToString();

    private static string EndpointKey(string host, int port) => $"{host}:{port}";
    private static string ZoneKey(GridSquare zone) => $"{zone.X},{zone.Y}";

    private void OnBoundaryStateChanged(GridSquare? zone, Vector2 normal, bool blocked) =>
        OneWayBoundaryStateChanged?.Invoke(zone, normal, blocked);

    private void ObserveOneWay(Task task, string operation)
    {
        if (task.IsCompletedSuccessfully)
        {
            return;
        }

        _ = task.ContinueWith(
            completed => _logger.LogDebug(completed.Exception, "One-way {Operation} dispatch failed", operation),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private void ObserveBackground(Task task, string operation)
    {
        _ = task.ContinueWith(
            completed => _logger.LogWarning(completed.Exception, "Background operation {Operation} failed", operation),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private async Task CleanupConnectionAsync()
    {
        IsConnected = false;
        _connectionLifetime?.Cancel();

        if (_polling is not null)
        {
            await _polling.DisposeAsync();
            _polling = null;
        }

        if (_rpcClient is not null)
        {
            _rpcClient.ConnectionStateChanged -= OnConnectionStateChanged;
        }

        if (_rpcHost is not null)
        {
            try
            {
                await _rpcHost.StopAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "RPC host stop was incomplete");
            }

            _rpcHost.Dispose();
        }

        _transitionCoordinator?.Dispose();
        if (_transitionPolicy is not null)
        {
            _transitionPolicy.BoundaryStateChanged -= OnBoundaryStateChanged;
        }

        _connectionLifetime?.Dispose();
        _connectionLifetime = null;
        _rpcHost = null;
        _rpcClient = null;
        _gameGranule = null;
        _observer = null;
        _observerReference = null;
        _transitionCoordinator = null;
        _transitionPolicy = null;
        _zoneStrategy = null;
        _serversByZone.Clear();
        _frameworkServerIdsByEndpoint.Clear();
    }

    public void UpdateZoneStats(ZoneStatistics stats) => ZoneStatsUpdated?.Invoke(stats);

    public void UpdateAvailableZones(List<GridSquare> availableZones) =>
        AvailableZonesUpdated?.Invoke(availableZones);

    public void UpdateAdjacentEntities(Dictionary<string, List<EntityState>> entitiesByZone) =>
        _cachedAdjacentEntities = entitiesByZone;

    public void HandleScoutAlert(ScoutAlert alert) => ScoutAlertReceived?.Invoke(alert);

    public async Task<double> GetServerFpsAsync()
    {
        if (_gameGranule is null || !IsConnected)
        {
            return 0;
        }

        try
        {
            return await _gameGranule.GetServerFps().WaitAsync(RequestTimeout);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Server FPS request failed");
            return 0;
        }
    }

    public void HandleGameOver(GameOverMessage message) => GameOverReceived?.Invoke(message);
    public void HandleGameRestarted()
    {
        if (_gamePhase.Observe(GamePhase.Playing))
        {
            GameRestartedReceived?.Invoke();
        }
    }

    public void HandleVictoryPause(VictoryPauseMessage message)
    {
        _gamePhase.Observe(GamePhase.VictoryPause);
        VictoryPauseReceived?.Invoke(message);
    }
    public void HandleChatMessage(ChatMessage message) => ChatMessageReceived?.Invoke(message);

    public async Task SendChatMessage(string message)
    {
        if (_gameGranule is null || !IsConnected)
        {
            return;
        }

        var chatMessage = new ChatMessage(
            PlayerId ?? "Unknown",
            PlayerName ?? "Unknown",
            message,
            DateTime.UtcNow,
            false);
        await _gameGranule.SendChatMessage(chatMessage);
    }

    public void HandleNetworkStats(NetworkStatistics stats)
    {
        _latestNetworkStats = stats;
        NetworkStatsUpdated?.Invoke(stats);
    }

    public NetworkStatistics? GetClientNetworkStats() => _clientNetworkTracker?.GetStats() ?? _latestNetworkStats;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DisconnectAsync();
        _lifecycle.Dispose();
        _subscription.Dispose();
        PlayerId = null;
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed record ResolvedActionServer(ActionServerInfo Info, string Host);
}

public record PlayerRegistrationResponse(
    PlayerInfo PlayerInfo,
    ActionServerInfo ActionServer,
    string? SessionKey = null,
    DateTime? SessionExpiresAt = null);
