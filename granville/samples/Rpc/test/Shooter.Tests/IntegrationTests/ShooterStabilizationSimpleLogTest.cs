using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Runtime;
using Shooter.Client.Common;
using Shooter.Shared.Models;
using Xunit;

namespace Shooter.Tests.IntegrationTests;

public sealed class ShooterStabilizationSimpleLogTest
{
    [Fact]
    public void Browser_client_does_not_own_competing_recovery_watchdogs()
    {
        var sampleRoot = FindSampleRoot();
        var gamePage = File.ReadAllText(Path.Combine(sampleRoot, "Shooter.Client", "Pages", "Game.razor"));
        var clientProgram = File.ReadAllText(Path.Combine(sampleRoot, "Shooter.Client", "Program.cs"));

        Assert.DoesNotContain("StartConnectionMonitoring", gamePage, StringComparison.Ordinal);
        Assert.DoesNotContain("_connectionMonitorTimer", gamePage, StringComparison.Ordinal);
        Assert.DoesNotContain("ClientHeartbeatService", clientProgram, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Polling_operations_do_not_overlap()
    {
        var concurrent = 0;
        var maximumConcurrent = 0;
        var calls = 0;
        await using var polling = new GameClientPollingLoop(NullLogger<GameClientPollingLoop>.Instance);

        polling.Start("probe", TimeSpan.FromMilliseconds(5), async cancellationToken =>
        {
            var active = Interlocked.Increment(ref concurrent);
            maximumConcurrent = Math.Max(maximumConcurrent, active);
            Interlocked.Increment(ref calls);
            await Task.Delay(20, cancellationToken);
            Interlocked.Decrement(ref concurrent);
        });

        await Task.Delay(90);

        Assert.Equal(1, maximumConcurrent);
        Assert.True(calls >= 3);
    }

    [Fact]
    public void Zone_policy_ignores_boundary_jitter_and_accepts_committed_crossing()
    {
        var policy = new ZoneTransitionPolicy(new GridSquare(0, 0));

        Assert.Equal(new GridSquare(0, 0), policy.Evaluate(new Vector2(501, 250)));
        Assert.Equal(new GridSquare(1, 0), policy.Evaluate(new Vector2(511, 250)));
        Assert.Equal(new GridSquare(0, 0), policy.CurrentZone);
    }

    [Fact]
    public void Zone_policy_blocks_immediate_return_to_previous_zone()
    {
        var policy = new ZoneTransitionPolicy(new GridSquare(0, 0));
        policy.CommitTransition(policy.Evaluate(new Vector2(511, 250)));

        var accepted = policy.Evaluate(new Vector2(499, 250));

        Assert.Equal(new GridSquare(1, 0), accepted);
        Assert.True(policy.IsBlocked);
        Assert.Equal(new GridSquare(0, 0), policy.BlockedZone);
    }

    [Fact]
    public void Zone_strategy_can_change_the_route_without_rebuilding_the_host()
    {
        var strategy = new ShooterZoneDetectionStrategy(new GridSquare(1, 2));
        Assert.Equal(1002, strategy.GetZoneId(default(GrainId)));

        strategy.SetCurrentZone(new GridSquare(3, 4));

        Assert.Equal(3004, strategy.GetZoneId(default(GrainId)));
    }

    [Fact]
    public void Authoritative_snapshot_releases_a_stale_victory_pause()
    {
        var phases = new GamePhaseSynchronizer();

        Assert.False(phases.Observe(GamePhase.VictoryPause));
        Assert.True(phases.Observe(GamePhase.Playing));
        Assert.False(phases.Observe(GamePhase.Playing));
    }

    [Fact]
    public async Task Transition_coordinator_rejects_overlapping_attempts()
    {
        using var coordinator = new ZoneTransitionCoordinator(NullLogger<ZoneTransitionCoordinator>.Instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = coordinator.TryTransitionAsync(
            new GridSquare(1, 0),
            async cancellationToken =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(cancellationToken);
                return true;
            },
            CancellationToken.None);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var second = await coordinator.TryTransitionAsync(
            new GridSquare(2, 0),
            _ => Task.FromResult(true),
            CancellationToken.None);
        release.SetResult();

        Assert.False(second);
        Assert.True(await first);
    }

    private static string FindSampleRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "Shooter.Client")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the Shooter sample root.");
    }
}
