using Orleans;
using Orleans.Concurrency;
using Granville.Rpc;
using Granville.Rpc.Security;
using Shooter.Shared.Models;

namespace Shooter.Shared.RpcInterfaces;

[Orleans.GenerateSerializer]
[Orleans.Alias("ConnectPlayerResult")]
public record ConnectPlayerResult
{
    [Orleans.Id(0)]
    public bool Success { get; init; }
    
    public ConnectPlayerResult(bool success)
    {
        Success = success;
    }
}

/// <summary>
/// Granule interface that can be accessed via Granville RPC.
/// Granville RPC exposes granule interfaces over UDP/TCP for high-performance game communication.
/// The term "Granule" distinguishes RPC grains from Orleans grains to avoid naming conflicts.
/// </summary>
/// <remarks>
/// Authorization attributes demonstrate the authorization system:
/// - Development mode uses AddRpcAuthorizationDevelopment() which allows anonymous by default
/// - [ServerOnly] on specific methods restricts to server-to-server calls (requires Server role)
/// When PSK authentication is enabled, add [Authorize] at interface level to require auth.
/// </remarks>
[ClientAccessible]  // This grain is accessible by game clients
public interface IGameGranule : Granville.Rpc.IRpcGrainInterfaceWithStringKey
{
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<string> ConnectPlayer(string playerId);
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task DisconnectPlayer(string playerId);
    
    // World-state responses commonly exceed a single UDP datagram once a zone is populated.
    // Reliable delivery enables transport fragmentation while the client-side polling loop
    // guarantees that snapshots never overlap or queue behind one another.
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<WorldState> GetWorldState();
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    [OneWay]
    Task UpdatePlayerInput(string playerId, Vector2 moveDirection, bool isShooting);
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    [OneWay]
    Task UpdatePlayerInputEx(string playerId, Vector2? moveDirection, Vector2? shootDirection);
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    [OneWay]
    Task UpdatePlayerInputSimple(string playerId, double moveX, double moveY, bool isShooting);
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.ReliableOrdered)]
    [ServerOnly]  // Only ActionServers can transfer entities between zones
    Task<bool> TransferEntityIn(string entityId, EntityType type, int subType, Vector2 position, Vector2 velocity, float health);
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<List<GridSquare>> GetAvailableZones();
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    [OneWay]
    [ServerOnly]  // Scout alerts are server-to-server
    Task ReceiveScoutAlert(GridSquare playerZone, Vector2 playerPosition);
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<WorldState> GetLocalWorldState();
    
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<ZoneStats> GetZoneStats();
    
    /// <summary>
    /// Gets the server's simulation FPS (frames per second) over the last 10 seconds.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<double> GetServerFps();
    
    /// <summary>
    /// Efficiently transfer a bullet trajectory to this zone.
    /// The bullet will be spawned at the calculated position based on current time.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    [OneWay]
    [ServerOnly]  // Only ActionServers can transfer bullets between zones
    Task TransferBulletTrajectory(string bulletId, int subType, Vector2 origin, Vector2 velocity, float spawnTime, float lifespan, string? ownerId, int team = 0);
    
    /// <summary>
    /// Subscribe to game updates via observer pattern.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task Subscribe(IGameObserver observer);

    /// <summary>
    /// Unsubscribe from game updates.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task Unsubscribe(IGameObserver observer);
    
    /// <summary>
    /// Stream world state updates continuously.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    IAsyncEnumerable<WorldState> StreamWorldStateUpdates();
    
    /// <summary>
    /// Stream zone statistics updates.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    IAsyncEnumerable<ZoneStatistics> StreamZoneStatistics();
    
    /// <summary>
    /// Stream entities in adjacent zones.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    IAsyncEnumerable<AdjacentZoneEntities> StreamAdjacentZoneEntities(string playerId);
    
    /// <summary>
    /// Send a chat message to all players in this zone.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    [OneWay]
    Task SendChatMessage(ChatMessage message);
    
    /// <summary>
    /// Receive a chat message forwarded from another zone/server.
    /// This prevents infinite recursion by not forwarding the message again.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    [OneWay]
    [ServerOnly]  // Only ActionServers can forward chat between zones
    Task ReceiveChatMessageFromOtherZone(ChatMessage message);
    
    /// <summary>
    /// Get recent chat messages for polling fallback when observer pattern is not supported.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<List<ChatMessage>> GetRecentChatMessages(DateTime since);
    
    /// <summary>
    /// Notify this zone that a bullet has been destroyed.
    /// Used for cross-zone coordination when bullets hit targets in neighbor zones.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    [OneWay]
    [ServerOnly]  // Only ActionServers can notify bullet destruction across zones
    Task NotifyBulletDestroyed(string bulletId);
    
    /// <summary>
    /// Gets the current network statistics for this server.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<NetworkStatistics> GetNetworkStatistics();
    
    /// <summary>
    /// Gets the current server time for heartbeat/connectivity checks.
    /// This is a lightweight call that should always succeed if the connection is alive.
    /// </summary>
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    Task<DateTime> GetServerTime();
}

/// <summary>
/// Container for adjacent zone entities to use with IAsyncEnumerable.
/// </summary>
[GenerateSerializer]
public class AdjacentZoneEntities
{
    [Id(0)] public Dictionary<string, List<EntityState>> EntitiesByZone { get; set; } = new();
    [Id(1)] public DateTime Timestamp { get; set; }
}
