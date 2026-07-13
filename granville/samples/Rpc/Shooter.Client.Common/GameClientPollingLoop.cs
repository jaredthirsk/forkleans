using Microsoft.Extensions.Logging;

namespace Shooter.Client.Common;

/// <summary>
/// Runs client polling operations sequentially, so a slow RPC cannot cause timer callbacks to
/// overlap and build an unbounded request backlog.
/// </summary>
public sealed class GameClientPollingLoop : IAsyncDisposable
{
    private readonly ILogger<GameClientPollingLoop> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _operations = new();

    public GameClientPollingLoop(ILogger<GameClientPollingLoop> logger)
    {
        _logger = logger;
    }

    public void Start(string name, TimeSpan interval, Func<CancellationToken, Task> operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(operation);

        _operations.Add(RunAsync(name, interval, operation, _stopping.Token));
    }

    private async Task RunAsync(
        string name,
        TimeSpan interval,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await operation(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Client polling operation {Operation} failed", name);
                }

                if (!await timer.WaitForNextTickAsync(cancellationToken))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();

        try
        {
            await Task.WhenAll(_operations);
        }
        catch (OperationCanceledException)
        {
        }

        _stopping.Dispose();
    }
}
