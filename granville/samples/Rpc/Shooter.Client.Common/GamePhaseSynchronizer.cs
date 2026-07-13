using Shooter.Shared.Models;

namespace Shooter.Client.Common;

/// <summary>
/// Reconciles transient observer notifications with the authoritative phase carried by world
/// snapshots. This prevents a zone transition from leaving client UX latched in a phase whose
/// restart notification was published before the client subscribed to the new zone.
/// </summary>
public sealed class GamePhaseSynchronizer
{
    public GamePhase CurrentPhase { get; private set; } = GamePhase.Playing;

    /// <summary>
    /// Records the current phase and reports whether a stale non-playing state was released.
    /// </summary>
    public bool Observe(GamePhase phase)
    {
        var resumedPlaying = phase == GamePhase.Playing && CurrentPhase != GamePhase.Playing;
        CurrentPhase = phase;
        return resumedPlaying;
    }
}
