using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Granville.Rpc.Protocol;
using Granville.Rpc.Zones;
using Orleans.Runtime;

namespace Granville.Rpc
{
    /// <summary>
    /// Manages multiple RPC connections to different servers with zone-based routing.
    /// </summary>
    internal class RpcConnectionManager : IDisposable
    {
        private readonly ILogger<RpcConnectionManager> _logger;
        private readonly ConcurrentDictionary<string, RpcConnection> _connections = new();
        private readonly ConcurrentDictionary<int, string> _zoneToServerMapping = new();
        private readonly SemaphoreSlim _connectionLock = new(1, 1);
        private bool _disposed;
        private IZoneDetectionStrategy _zoneDetectionStrategy;

        public RpcConnectionManager(ILogger<RpcConnectionManager> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// Sets the zone detection strategy for routing grains to specific servers.
        /// </summary>
        public void SetZoneDetectionStrategy(IZoneDetectionStrategy strategy)
        {
            _zoneDetectionStrategy = strategy;
            _logger.LogInformation("Zone detection strategy set to: {StrategyType}", strategy?.GetType().Name ?? "none");
        }

        /// <summary>
        /// Adds or updates a connection to a server. Zone mappings are not touched here: they
        /// are owned by <see cref="RefreshServerZoneMappings"/>, which reconciles (prunes as
        /// well as adds) against each handshake acknowledgment. This method used to take an
        /// optional insert-only zone id — exactly the non-pruning trap validation-1 M4 was
        /// about — with no remaining caller using it (validation-2 V2-5).
        /// </summary>
        public async Task AddConnectionAsync(string serverId, RpcConnection connection)
        {
            if (connection == null)
            {
                // Storing a null would make GetConnectionForRequest's IsAvailable scan throw
                // NullReferenceException later, far from the cause (validation-1 L2).
                throw new ArgumentNullException(nameof(connection));
            }

            await _connectionLock.WaitAsync();
            try
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(RpcConnectionManager));

                // Add or update the connection
                var added = _connections.TryAdd(serverId, connection);
                if (!added)
                {
                    // Connection already exists, check if it's the same instance
                    if (_connections.TryGetValue(serverId, out var oldConnection))
                    {
                        if (!ReferenceEquals(oldConnection, connection))
                        {
                            // Only dispose if it's a different connection
                            oldConnection.Dispose();
                            _connections[serverId] = connection;
                        }
                        // If it's the same connection, just update zone mapping below
                    }
                    else
                    {
                        _connections[serverId] = connection;
                    }
                }

                _logger.LogInformation("Added connection to server {ServerId}", serverId);
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        /// <summary>
        /// Updates zone-to-server mappings from server information.
        /// </summary>
        public void UpdateZoneMappings(Dictionary<int, string> zoneMappings)
        {
            if (zoneMappings == null) return;

            foreach (var kvp in zoneMappings)
            {
                _zoneToServerMapping[kvp.Key] = kvp.Value;
            }

            _logger.LogDebug("Updated zone mappings: {Count} zones mapped", zoneMappings.Count);
        }

        /// <summary>
        /// Reconciles the zone mappings claimed by one server against a fresh handshake
        /// acknowledgment: the zones it claims (its own claimed zone id plus any entries in its
        /// reported mapping that point at itself) are added or updated, and zones it no longer
        /// claims are removed. A server is authoritative only for itself: entries in its ack
        /// that point at <em>other</em> servers are ignored — applying them additively would
        /// let server S re-point zone Z at server T with nothing ever reconciling it, the same
        /// never-pruned trap in cross-server form (validation-2 V2-5; the RPC server does not
        /// currently populate the cross-server mapping at all). Without the pruning, a server
        /// that restarts owning a different zone would leave its old zone mapped to it, and
        /// zone-targeted requests would land on a server that no longer serves that zone -
        /// silently (validation-1 M4).
        /// </summary>
        /// <param name="serverId">The server whose handshake acknowledgment is being applied.</param>
        /// <param name="claimedZoneId">The zone the server claims as its own, if any.</param>
        /// <param name="zoneToServerMapping">The server's view of zone ownership, if provided.</param>
        public void RefreshServerZoneMappings(string serverId, int? claimedZoneId, Dictionary<int, string> zoneToServerMapping)
        {
            var claimed = new HashSet<int>();
            if (claimedZoneId.HasValue)
            {
                claimed.Add(claimedZoneId.Value);
            }

            if (zoneToServerMapping != null)
            {
                foreach (var kvp in zoneToServerMapping)
                {
                    if (kvp.Value == serverId)
                    {
                        claimed.Add(kvp.Key);
                    }
                }
            }

            var pruned = 0;
            foreach (var kvp in _zoneToServerMapping)
            {
                if (kvp.Value == serverId && !claimed.Contains(kvp.Key))
                {
                    // Conditional removal: only drop the exact stale pair, so a concurrent
                    // update that re-points the zone at another server is not clobbered.
                    if (((ICollection<KeyValuePair<int, string>>)_zoneToServerMapping).Remove(kvp))
                    {
                        pruned++;
                    }
                }
            }

            foreach (var zoneId in claimed)
            {
                _zoneToServerMapping[zoneId] = serverId;
            }

            if (pruned > 0 || claimed.Count > 0)
            {
                _logger.LogInformation(
                    "Refreshed zone mappings for server {ServerId}: {ClaimedCount} zone(s) claimed, {PrunedCount} stale mapping(s) removed",
                    serverId, claimed.Count, pruned);
            }
        }

        /// <summary>
        /// Gets a connection for a specific server ID.
        /// </summary>
        public RpcConnection GetConnection(string serverId)
        {
            if (_connections.TryGetValue(serverId, out var connection))
            {
                return connection;
            }
            return null;
        }

        /// <summary>
        /// Gets a connection for a specific zone ID.
        /// </summary>
        public RpcConnection GetConnectionForZone(int zoneId)
        {
            if (_zoneToServerMapping.TryGetValue(zoneId, out var serverId))
            {
                return GetConnection(serverId);
            }
            return null;
        }

        /// <summary>
        /// Gets the best connection for a request, considering zone routing. A zone-targeted
        /// request (explicit target zone, or a zone resolved by the detection strategy) whose
        /// zone has no mapped server fails with <see cref="RpcZoneUnavailableException"/>: the
        /// mapping is gone once that zone's server transitions to Failed/Closed, and quietly
        /// executing the request on whichever server happens to be available would land it on a
        /// server that does not serve the target zone — the misrouting the zone-retention
        /// requirement exists to prevent (validation-2 V2-1). Only zone-agnostic requests take
        /// the first-available fallback below.
        /// </summary>
        public RpcConnection GetConnectionForRequest(RpcRequest request)
        {
            // First check if request has an explicit target zone
            if (request.TargetZoneId.HasValue)
            {
                var connection = GetConnectionForZone(request.TargetZoneId.Value);
                if (connection != null)
                {
                    _logger.LogDebug("Routing request to explicit zone {ZoneId} via server {ServerId}",
                        request.TargetZoneId.Value,
                        _zoneToServerMapping.GetValueOrDefault(request.TargetZoneId.Value));
                    return connection;
                }

                throw ZoneUnavailable(request.TargetZoneId.Value, "explicitly targeted by the request");
            }

            // Try to determine zone using the zone detection strategy
            if (_zoneDetectionStrategy != null && request.GrainId != default(GrainId))
            {
                var detectedZoneId = _zoneDetectionStrategy.GetZoneId(request.GrainId);
                if (detectedZoneId.HasValue)
                {
                    var connection = GetConnectionForZone(detectedZoneId.Value);
                    if (connection != null)
                    {
                        _logger.LogDebug("Zone detection strategy routed grain {GrainId} to zone {ZoneId} via server {ServerId}",
                            request.GrainId,
                            detectedZoneId.Value,
                            _zoneToServerMapping.GetValueOrDefault(detectedZoneId.Value));
                        return connection;
                    }

                    throw ZoneUnavailable(detectedZoneId.Value, $"resolved for grain {request.GrainId} by the zone detection strategy");
                }
            }

            // Zone-agnostic request: fall back to the first usable connection, preferring
            // healthy ones over entries that are mid-reconnection (kept registered as routing
            // placeholders). If none is healthy, return a placeholder so the caller fails fast
            // with a typed connection-lost error rather than "no connections".
            var firstConnection = _connections.Values.FirstOrDefault(c => c.IsAvailable)
                ?? _connections.Values.FirstOrDefault();
            if (firstConnection == null)
            {
                throw new InvalidOperationException("No RPC connections available");
            }

            _logger.LogDebug("No zone routing available, using first available connection to server {ServerId}",
                firstConnection.ServerId);
            return firstConnection;
        }

        private RpcZoneUnavailableException ZoneUnavailable(int zoneId, string how)
        {
            _logger.LogWarning("No server currently maps zone {ZoneId} ({How}); failing the request instead of routing it to another zone's server",
                zoneId, how);
            return new RpcZoneUnavailableException(zoneId,
                $"No RPC server currently serves zone {zoneId} ({how}); the request was not sent. " +
                "The zone's server may have exhausted reconnection attempts (Failed) or never announced this zone.");
        }

        /// <summary>
        /// Removes a connection to a server.
        /// </summary>
        public async Task RemoveConnectionAsync(string serverId)
        {
            await _connectionLock.WaitAsync();
            try
            {
                if (_connections.TryRemove(serverId, out var connection))
                {
                    connection.Dispose();

                    // Remove any zone mappings for this server
                    var zonesToRemove = _zoneToServerMapping
                        .Where(kvp => kvp.Value == serverId)
                        .Select(kvp => kvp.Key)
                        .ToList();

                    foreach (var zoneId in zonesToRemove)
                    {
                        _zoneToServerMapping.TryRemove(zoneId, out _);
                    }

                    _logger.LogInformation("Removed connection to server {ServerId} and {ZoneCount} zone mappings", 
                        serverId, zonesToRemove.Count);
                }
            }
            finally
            {
                _connectionLock.Release();
            }
        }

        /// <summary>
        /// Gets all active connections.
        /// </summary>
        public IReadOnlyDictionary<string, RpcConnection> GetAllConnections()
        {
            return _connections;
        }

        /// <summary>
        /// Gets all zone mappings.
        /// </summary>
        public IReadOnlyDictionary<int, string> GetZoneMappings()
        {
            return _zoneToServerMapping;
        }

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;
            _connectionLock.Wait();
            try
            {
                foreach (var connection in _connections.Values)
                {
                    connection.Dispose();
                }
                _connections.Clear();
                _zoneToServerMapping.Clear();
            }
            finally
            {
                _connectionLock.Release();
                _connectionLock.Dispose();
            }
        }
    }
}