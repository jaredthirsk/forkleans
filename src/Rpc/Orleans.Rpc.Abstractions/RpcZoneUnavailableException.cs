using System;

namespace Granville.Rpc
{
    /// <summary>
    /// Thrown when a request that targets a specific zone — explicitly via a target zone id, or
    /// through a zone-detection strategy — cannot be sent because no connected server currently
    /// maps to that zone. The most common cause is the zone's server having exhausted its
    /// reconnection attempts and transitioned to <see cref="RpcConnectionState.Failed"/>, which
    /// removes its zone mappings.
    /// </summary>
    /// <remarks>
    /// A zone-targeted request is never silently routed to a server that does not serve its
    /// zone: during an outage (<see cref="RpcConnectionState.Reconnecting"/>) the retained
    /// mapping makes it fail fast with <see cref="RpcConnectionLostException"/>, and once the
    /// mapping is gone it fails with this exception instead of falling back to an arbitrary
    /// server. Only zone-agnostic requests (no target zone and no zone detected) use the
    /// first-available-connection fallback.
    /// </remarks>
    public class RpcZoneUnavailableException : Exception
    {
        public RpcZoneUnavailableException(int zoneId, string message)
            : base(message)
        {
            ZoneId = zoneId;
        }

        /// <summary>The zone the request targeted.</summary>
        public int ZoneId { get; }
    }
}
