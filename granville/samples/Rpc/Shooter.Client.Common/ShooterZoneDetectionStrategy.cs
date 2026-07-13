using Granville.Rpc.Zones;
using Orleans.Runtime;
using Shooter.Shared.Models;

namespace Shooter.Client.Common;

/// <summary>Routes the shared game granule reference to the player's current Shooter zone.</summary>
public sealed class ShooterZoneDetectionStrategy : IZoneDetectionStrategy
{
    private int _zoneId;

    public ShooterZoneDetectionStrategy(GridSquare initialZone)
    {
        SetCurrentZone(initialZone);
    }

    public int? GetZoneId(GrainId grainId) => Volatile.Read(ref _zoneId);

    public int? GetZoneId(GrainType grainType, string grainKey) => Volatile.Read(ref _zoneId);

    public void SetCurrentZone(GridSquare zone)
    {
        // This formula is the public zone identity advertised by the ActionServer handshake.
        Volatile.Write(ref _zoneId, checked(zone.X * 1000 + zone.Y));
    }
}
