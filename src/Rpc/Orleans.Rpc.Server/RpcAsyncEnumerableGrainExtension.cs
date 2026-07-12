using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Granville.Rpc.Configuration;

namespace Granville.Rpc
{
    /// <summary>
    /// Server-side support for <see cref="IAsyncEnumerable{T}"/>-returning grain methods over
    /// RPC. Implements Orleans' public <see cref="IAsyncEnumerableGrainExtension"/> contract —
    /// the client side (generated proxies, <c>AsyncEnumerableRequest&lt;T&gt;</c>,
    /// <c>AsyncEnumeratorProxy&lt;T&gt;</c>) ships in Orleans.Core.Abstractions and drives the
    /// enumeration as ordinary unary calls: <see cref="StartEnumeration{T}"/>, then
    /// <see cref="MoveNext{T}"/> polls, then <see cref="DisposeAsync(Guid)"/> teardown.
    /// </summary>
    /// <remarks>
    /// This is a from-scratch implementation over public APIs (the fork-exit constraint), not
    /// a port of Orleans' internal <c>AsyncEnumerableGrainExtension</c>, and it differs where
    /// RPC semantics differ from silo semantics:
    /// <list type="bullet">
    /// <item>The extension interface's methods are <c>[AlwaysInterleave]</c>, and interleaved
    /// RPC turns run genuinely concurrently (no single-threaded activation), so all state is
    /// lock-guarded and expiry runs on a plain <see cref="Timer"/> rather than a grain timer.</item>
    /// <item>A MoveNext poll long-waits at most
    /// <see cref="RpcServerOptions.AsyncEnumerableMoveNextTime"/> before returning
    /// <see cref="EnumerationResult.Heartbeat"/>, keeping polls under the client's request
    /// timeout; the client re-polls transparently.</item>
    /// <item>Enumerators not polled within
    /// <see cref="RpcServerOptions.AsyncEnumerableExpirationTime"/> are cancelled and disposed
    /// — the leak guard for clients that vanish without teardown (crash, connection loss).</item>
    /// </list>
    /// One instance exists per activation (surfaced via
    /// <see cref="SimpleRpcGrainContext.GetComponent{TComponent}"/>); the activation disposes
    /// it on deactivation, after in-flight turns drain, so no enumerator survives its
    /// activation.
    /// </remarks>
    internal sealed class RpcAsyncEnumerableGrainExtension : IAsyncEnumerableGrainExtension, IAsyncDisposable
    {
        private readonly IGrainContext _grainContext;
        private readonly ILogger _logger;
        private readonly TimeSpan _moveNextTime;
        private readonly TimeSpan _expiration;
        private readonly object _lock = new();
        private readonly Dictionary<Guid, EnumeratorEntry> _enumerators = new();
        private Timer? _expirationTimer;
        private bool _stopping;
        private bool _disposed;

        public RpcAsyncEnumerableGrainExtension(IGrainContext grainContext, RpcServerOptions options, ILogger logger)
        {
            _grainContext = grainContext ?? throw new ArgumentNullException(nameof(grainContext));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _moveNextTime = options.AsyncEnumerableMoveNextTime > TimeSpan.Zero
                ? options.AsyncEnumerableMoveNextTime
                : RpcServerOptions.DEFAULT_ASYNC_ENUMERABLE_MOVE_NEXT_TIME;
            _expiration = options.AsyncEnumerableExpirationTime;
        }

        private sealed class EnumeratorEntry
        {
            public IAsyncDisposable Enumerator = null!;
            public Task<bool>? MoveNextTask;
            public CancellationTokenSource Cts = null!;
            public TaskCompletionSource DeactivationRequested { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            public long LastSeenTimestamp;
            public int MaxBatchSize;
            public int ActivePolls;
        }

        /// <inheritdoc/>
        public ValueTask<(EnumerationResult Status, object Value)> StartEnumeration<T>(Guid requestId, IAsyncEnumerableRequest<T> request)
        {
            // The request is the streamed method's own generated invokable: binding it to the
            // grain context and invoking it is the same invokable-carried dispatch as unary
            // calls — no ordinals, no reflection lookup.
            request.SetTarget(_grainContext);
            var enumerable = request.InvokeImplementation();

            var cts = new CancellationTokenSource();
            IAsyncEnumerator<T> enumerator;
            try
            {
                enumerator = enumerable.GetAsyncEnumerator(cts.Token);
            }
            catch
            {
                cts.Dispose();
                throw;
            }

            var entry = new EnumeratorEntry
            {
                Enumerator = enumerator,
                Cts = cts,
                LastSeenTimestamp = Environment.TickCount64,
                MaxBatchSize = Math.Max(1, request.MaxBatchSize),
            };

            bool aborted;
            lock (_lock)
            {
                aborted = _stopping || _disposed;
                if (!aborted)
                {
                    if (!_enumerators.TryAdd(requestId, entry))
                    {
                        // Tear the fresh enumerator down outside the caller's view; the
                        // duplicate id is a caller bug.
                        _ = DisposeEntrySafeAsync(entry);
                        throw new InvalidOperationException($"An enumerator with id {requestId} already exists.");
                    }

                    entry.ActivePolls = 1;
                    EnsureExpirationTimerLocked();
                }
            }

            if (aborted)
            {
                // Lost the race with deactivation: the activation is tearing down and a
                // successor will own any retry. Report the enumeration as gone — the client
                // surfaces EnumerationAbortedException.
                return AbortFreshEnumerationAsync(entry);
            }

            return PollAsync(requestId, entry, enumerator);
        }

        /// <inheritdoc/>
        public ValueTask<(EnumerationResult Status, object Value)> MoveNext<T>(Guid requestId)
        {
            EnumeratorEntry? entry;
            IAsyncEnumerator<T>? typedEnumerator;
            lock (_lock)
            {
                if (!_enumerators.TryGetValue(requestId, out entry))
                {
                    return new((EnumerationResult.MissingEnumeratorError, default(object)!));
                }

                typedEnumerator = entry.Enumerator as IAsyncEnumerator<T>;
                if (typedEnumerator is null)
                {
                    _enumerators.Remove(requestId);
                }
                else
                {
                    entry.LastSeenTimestamp = Environment.TickCount64;
                    entry.ActivePolls++;
                }
            }

            if (typedEnumerator is null)
            {
                return DisposeTypeMismatchAsync(requestId, entry, typeof(T));
            }

            return PollAsync(requestId, entry, typedEnumerator);
        }

        /// <inheritdoc/>
        public ValueTask DisposeAsync(Guid requestId)
        {
            EnumeratorEntry? entry;
            lock (_lock)
            {
                _enumerators.Remove(requestId, out entry);
            }

            return entry is null ? ValueTask.CompletedTask : new ValueTask(DisposeEntrySafeAsync(entry));
        }

        private async ValueTask<(EnumerationResult Status, object Value)> MoveNextCoreAsync<T>(
            Guid requestId,
            EnumeratorEntry entry,
            IAsyncEnumerator<T> enumerator)
        {
            // Fast path: batch up synchronously-available items into a single response, up to
            // MaxBatchSize (mirrors Orleans' batching contract, including the single-element /
            // list-growth shape the client-side proxy expects).
            if (entry.MoveNextTask is null)
            {
                var batchSize = 0;
                object? result = null;
                try
                {
                    while (batchSize < entry.MaxBatchSize)
                    {
                        var moveNext = enumerator.MoveNextAsync();
                        if (!moveNext.IsCompletedSuccessfully)
                        {
                            // Producer went asynchronous: park the pending advance for this or
                            // a later poll to observe.
                            entry.MoveNextTask = moveNext.AsTask();
                            break;
                        }

                        if (moveNext.Result)
                        {
                            batchSize++;
                            var value = enumerator.Current;
                            if (batchSize == 1)
                            {
                                result = value;
                            }
                            else if (batchSize == 2)
                            {
                                result = new List<T> { (T)result!, value };
                            }
                            else
                            {
                                ((List<T>)result!).Add(value);
                            }
                        }
                        else
                        {
                            await RemoveAndDisposeAsync(requestId).ConfigureAwait(false);
                            return batchSize switch
                            {
                                0 => (EnumerationResult.Completed, default(object)!),
                                1 => (EnumerationResult.CompletedWithElement, result!),
                                _ => (EnumerationResult.CompletedWithBatch, result!),
                            };
                        }
                    }
                }
                catch (Exception)
                {
                    await RemoveAndDisposeAsync(requestId).ConfigureAwait(false);
                    throw;
                }

                if (batchSize == 1)
                {
                    return (EnumerationResult.Element, result!);
                }

                if (batchSize > 1)
                {
                    return (EnumerationResult.Batch, result!);
                }
            }

            // Slow path: nothing available synchronously. Wait for the parked advance up to
            // the long-poll bound, then heartbeat so the poll never outlives the client's
            // request timeout.
            var pending = entry.MoveNextTask!;
            if (!pending.IsCompleted)
            {
                var winner = await Task.WhenAny(
                    pending,
                    Task.Delay(_moveNextTime),
                    entry.DeactivationRequested.Task).ConfigureAwait(false);
                if (winner == entry.DeactivationRequested.Task)
                {
                    // End the in-flight turn promptly so deactivation can finish draining.
                    // The extension owns and disposes the entry after that drain; returning
                    // MissingEnumeratorError makes the client observe EnumerationAbortedException.
                    return (EnumerationResult.MissingEnumeratorError, default(object)!);
                }

                if (winner != pending)
                {
                    return (EnumerationResult.Heartbeat, default(object)!);
                }
            }

            entry.MoveNextTask = null;
            bool hasValue;
            try
            {
                hasValue = await pending.ConfigureAwait(false);
            }
            catch (Exception)
            {
                await RemoveAndDisposeAsync(requestId).ConfigureAwait(false);
                throw;
            }

            lock (_lock)
            {
                entry.LastSeenTimestamp = Environment.TickCount64;
            }

            if (hasValue)
            {
                object value;
                try
                {
                    value = enumerator.Current!;
                }
                catch (Exception)
                {
                    await RemoveAndDisposeAsync(requestId).ConfigureAwait(false);
                    throw;
                }

                return (EnumerationResult.Element, value);
            }

            await RemoveAndDisposeAsync(requestId).ConfigureAwait(false);
            return (EnumerationResult.Completed, default(object)!);
        }

        private async ValueTask<(EnumerationResult Status, object Value)> PollAsync<T>(
            Guid requestId,
            EnumeratorEntry entry,
            IAsyncEnumerator<T> enumerator)
        {
            try
            {
                return await MoveNextCoreAsync(requestId, entry, enumerator).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    entry.ActivePolls--;
                    entry.LastSeenTimestamp = Environment.TickCount64;
                }
            }
        }

        private async ValueTask<(EnumerationResult Status, object Value)> DisposeTypeMismatchAsync(
            Guid requestId,
            EnumeratorEntry entry,
            Type requestedType)
        {
            await DisposeEntrySafeAsync(entry).ConfigureAwait(false);
            throw new InvalidCastException(
                $"Enumerator {requestId} is not an IAsyncEnumerator<T> of {requestedType}.");
        }

        private static async ValueTask<(EnumerationResult Status, object Value)> AbortFreshEnumerationAsync(EnumeratorEntry entry)
        {
            entry.Cts.Cancel();
            try
            {
                await entry.Enumerator.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                entry.Cts.Dispose();
            }

            return (EnumerationResult.MissingEnumeratorError, default(object)!);
        }

        private async Task RemoveAndDisposeAsync(Guid requestId)
        {
            EnumeratorEntry? entry;
            lock (_lock)
            {
                _enumerators.Remove(requestId, out entry);
            }

            if (entry is not null)
            {
                await DisposeEntrySafeAsync(entry).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Cancels and disposes one enumeration: signal the token (observed by producers via
        /// their <c>[EnumeratorCancellation]</c> parameter), let any in-flight advance settle
        /// (C# async iterators reject DisposeAsync while a MoveNextAsync is pending), then
        /// dispose the enumerator, which runs the producer's <c>finally</c> blocks. Never
        /// throws — teardown failures are logged.
        /// </summary>
        private async Task DisposeEntrySafeAsync(EnumeratorEntry entry)
        {
            try
            {
                entry.Cts.Cancel();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error cancelling async-enumerable enumerator for grain {GrainId}", _grainContext.GrainId);
            }

            try
            {
                if (entry.MoveNextTask is { } pendingAdvance)
                {
                    try
                    {
                        await pendingAdvance.ConfigureAwait(false);
                    }
                    catch
                    {
                        // Only observing the pending advance so DisposeAsync is legal; its
                        // fault is the enumeration's fault, not the teardown's.
                    }
                }

                await entry.Enumerator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing async-enumerable enumerator for grain {GrainId}", _grainContext.GrainId);
            }
            finally
            {
                entry.Cts.Dispose();
            }
        }

        private void EnsureExpirationTimerLocked()
        {
            if (_expirationTimer is not null
                || _expiration <= TimeSpan.Zero
                || _expiration == Timeout.InfiniteTimeSpan)
            {
                return;
            }

            var period = TimeSpan.FromMilliseconds(Math.Max(_expiration.TotalMilliseconds / 4, 1000));
            _expirationTimer = new Timer(static state => ((RpcAsyncEnumerableGrainExtension)state!).SweepExpired(), this, period, period);
        }

        private void SweepExpired()
        {
            List<KeyValuePair<Guid, EnumeratorEntry>>? expired = null;
            var now = Environment.TickCount64;
            lock (_lock)
            {
                foreach (var kvp in _enumerators)
                {
                    if (kvp.Value.ActivePolls == 0
                        && now - kvp.Value.LastSeenTimestamp > _expiration.TotalMilliseconds)
                    {
                        (expired ??= new()).Add(kvp);
                    }
                }

                if (expired is not null)
                {
                    foreach (var kvp in expired)
                    {
                        _enumerators.Remove(kvp.Key);
                    }
                }
            }

            if (expired is not null)
            {
                foreach (var kvp in expired)
                {
                    _logger.LogWarning(
                        "Expiring async-enumerable enumerator {RequestId} for grain {GrainId}: not polled within {Expiration}",
                        kvp.Key, _grainContext.GrainId, _expiration);
                    _ = DisposeEntrySafeAsync(kvp.Value);
                }
            }
        }

        /// <summary>
        /// Stops accepting new enumerations and wakes parked polls so the activation's turn
        /// drain is not held for the full long-poll interval. Enumerator cancellation and
        /// disposal still happen in <see cref="DisposeAsync()"/> after the drain, avoiding a
        /// concurrent <c>MoveNextAsync</c>/<c>DisposeAsync</c> race.
        /// </summary>
        public void BeginDeactivation()
        {
            Timer? expirationTimer;
            lock (_lock)
            {
                if (_stopping || _disposed)
                {
                    return;
                }

                _stopping = true;
                expirationTimer = _expirationTimer;
                _expirationTimer = null;
                foreach (var entry in _enumerators.Values)
                {
                    entry.DeactivationRequested.TrySetResult();
                }
            }

            expirationTimer?.Dispose();
        }

        /// <summary>
        /// Tears down every live enumeration. Called by the activation during deactivation,
        /// after in-flight turns drain, so producers stop before <c>OnDeactivateAsync</c> runs.
        /// Subsequent polls reach a fresh activation, find no enumerator, and the consumer
        /// gets <c>EnumerationAbortedException</c> — streams never silently restart.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            List<EnumeratorEntry> entries;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _stopping = true;
                _disposed = true;
                entries = new List<EnumeratorEntry>(_enumerators.Values);
                _enumerators.Clear();
            }

            _expirationTimer?.Dispose();

            foreach (var entry in entries)
            {
                await DisposeEntrySafeAsync(entry).ConfigureAwait(false);
            }
        }
    }
}
