using Microsoft.Extensions.Logging;
using Shooter.Shared.Models;

namespace Shooter.Client.Common;

/// <summary>Serializes and rate-limits network zone transitions.</summary>
public sealed class ZoneTransitionCoordinator : IDisposable
{
    private static readonly TimeSpan ConfirmationDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    private readonly ILogger<ZoneTransitionCoordinator> _logger;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private DateTime _retryAfter;
    private int _isTransitioning;

    public ZoneTransitionCoordinator(ILogger<ZoneTransitionCoordinator> logger)
    {
        _logger = logger;
    }

    public bool IsTransitioning => Volatile.Read(ref _isTransitioning) != 0;

    public async Task<bool> TryTransitionAsync(
        GridSquare targetZone,
        Func<CancellationToken, Task<bool>> transition,
        CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow < _retryAfter || !await _transition.WaitAsync(0, cancellationToken))
        {
            return false;
        }

        Interlocked.Exchange(ref _isTransitioning, 1);
        try
        {
            await Task.Delay(ConfirmationDelay, cancellationToken);
            var succeeded = await transition(cancellationToken);
            if (!succeeded)
            {
                _retryAfter = DateTime.UtcNow + RetryDelay;
            }

            return succeeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            _retryAfter = DateTime.UtcNow + RetryDelay;
            _logger.LogWarning(exception, "Transition to zone ({X},{Y}) failed", targetZone.X, targetZone.Y);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _isTransitioning, 0);
            _transition.Release();
        }
    }

    public void Dispose() => _transition.Dispose();
}
