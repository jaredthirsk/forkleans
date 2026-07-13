using Shooter.Client.Common.Configuration;
using Shooter.Shared.Models;

namespace Shooter.Client.Common;

/// <summary>
/// Owns the one-way-boundary UX state. Network transitions consume its accepted zone, but no
/// networking or connection recovery is performed here.
/// </summary>
public sealed class ZoneTransitionPolicy
{
    private GridSquare _currentZone;
    private GridSquare? _previousZone;
    private DateTime _boundaryActivatedAt;
    private bool _isBlocked;
    private Vector2 _boundaryNormal = Vector2.Zero;

    public ZoneTransitionPolicy(GridSquare initialZone)
    {
        _currentZone = initialZone;
    }

    public event Action<GridSquare?, Vector2, bool>? BoundaryStateChanged;

    public GridSquare CurrentZone => _currentZone;
    public bool IsBlocked => _isBlocked;
    public GridSquare? BlockedZone => _isBlocked ? _previousZone : null;
    public Vector2 BoundaryNormal => _boundaryNormal;

    public GridSquare Evaluate(Vector2 position)
    {
        var detectedZone = GridSquare.FromPosition(position);
        if (detectedZone == _currentZone)
        {
            ExpireBoundaryIfNeeded();
            return _currentZone;
        }

        var distance = DistanceIntoZone(position, detectedZone, _currentZone);
        if (_previousZone == detectedZone &&
            distance >= 0 &&
            distance < ClientConfiguration.ZoneReentryThresholdUnits)
        {
            SetBlocked(true);
            return _currentZone;
        }

        if (distance >= 0 && distance < ClientConfiguration.ZoneBoundaryFluctuationThresholdUnits)
        {
            return _currentZone;
        }

        return detectedZone;
    }

    public void CommitTransition(GridSquare zone)
    {
        if (zone == _currentZone)
        {
            return;
        }

        var previous = _currentZone;
        _currentZone = zone;
        _previousZone = previous;
        _boundaryNormal = CalculateBoundaryNormal(zone, previous);
        _boundaryActivatedAt = DateTime.UtcNow;
        _isBlocked = false;
        BoundaryStateChanged?.Invoke(_previousZone, _boundaryNormal, false);
    }

    public Vector2 ApplyMovement(Vector2 movement)
    {
        if (!_isBlocked || movement == Vector2.Zero || _boundaryNormal == Vector2.Zero)
        {
            return movement;
        }

        var dot = Vector2.Dot(movement, _boundaryNormal);
        return dot < 0 ? movement - _boundaryNormal * (1.6f * dot) : movement;
    }

    private void ExpireBoundaryIfNeeded()
    {
        if (_previousZone is null || _boundaryActivatedAt == default ||
            (DateTime.UtcNow - _boundaryActivatedAt).TotalSeconds < ClientConfiguration.OneWayTimeoutSeconds)
        {
            return;
        }

        _previousZone = null;
        _boundaryNormal = Vector2.Zero;
        _boundaryActivatedAt = default;
        SetBlocked(false);
        BoundaryStateChanged?.Invoke(null, Vector2.Zero, false);
    }

    private void SetBlocked(bool blocked)
    {
        if (_isBlocked == blocked)
        {
            return;
        }

        _isBlocked = blocked;
        BoundaryStateChanged?.Invoke(_previousZone, _boundaryNormal, blocked);
    }

    private static float DistanceIntoZone(Vector2 position, GridSquare target, GridSquare source)
    {
        if (Math.Abs(target.X - source.X) + Math.Abs(target.Y - source.Y) != 1)
        {
            return -1;
        }

        if (target.X > source.X) return position.X - target.X * GridSquare.Size;
        if (target.X < source.X) return (target.X + 1) * GridSquare.Size - position.X;
        if (target.Y > source.Y) return position.Y - target.Y * GridSquare.Size;
        return (target.Y + 1) * GridSquare.Size - position.Y;
    }

    private static Vector2 CalculateBoundaryNormal(GridSquare current, GridSquare previous)
    {
        if (previous.X > current.X) return new Vector2(-1, 0);
        if (previous.X < current.X) return new Vector2(1, 0);
        if (previous.Y > current.Y) return new Vector2(0, -1);
        if (previous.Y < current.Y) return new Vector2(0, 1);
        return Vector2.Zero;
    }
}
