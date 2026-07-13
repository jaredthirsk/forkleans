using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Granville.Rpc.Configuration;
using Granville.Rpc.Hosting;
using Orleans;
using Orleans.Concurrency;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization.Invocation;

namespace Granville.Rpc
{
    /// <summary>
    /// Simplified grain context for RPC mode. Provides the Orleans activation semantics that
    /// matter for correctness — per-activation turn-based execution, lifecycle hooks and
    /// deactivation — without porting the Orleans scheduler:
    /// <list type="bullet">
    /// <item>Requests execute one turn at a time (a turn is the whole request, until its
    /// returned task completes). Grain classes marked <see cref="ReentrantAttribute"/> and
    /// interface methods marked <see cref="AlwaysInterleaveAttribute"/> bypass the gate; unlike
    /// Orleans, such calls run genuinely concurrently (no single-threaded interleaving).</item>
    /// <item><see cref="IGrainBase.OnActivateAsync"/> completes before the first turn;
    /// <see cref="IGrainBase.OnDeactivateAsync"/> runs after in-flight turns drain.</item>
    /// </list>
    /// </summary>
    internal class SimpleRpcGrainContext : IGrainContext
    {
        private enum ActivationState
        {
            Activating,
            Active,
            Deactivating,
            Deactivated,
            Invalid,
        }

        private static readonly ConcurrentDictionary<MethodInfo, bool> AlwaysInterleaveCache = new();

        private readonly ILogger _logger;
        private readonly GrainClassMap _grainClassMap;
        private readonly bool _isReentrant;
        private readonly TimeSpan _deactivationTimeout;
        private readonly Action<SimpleRpcGrainContext>? _onDeactivated;
        private readonly TaskCompletionSource _deactivatedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly object _lock = new();
        private ActivationState _state = ActivationState.Activating;
        private Task _tail = Task.CompletedTask;
        private int _inFlightTurns;
        private long _lastActivityTimestamp = Environment.TickCount64;
        private TaskCompletionSource? _drainedTcs;
        private Task? _activationTask;
        private bool _activated;
        private RpcAsyncEnumerableGrainExtension? _asyncEnumerableExtension;

        public SimpleRpcGrainContext(
            GrainAddress address,
            GrainType grainType,
            IServiceProvider serviceProvider,
            ILogger logger,
            TimeSpan deactivationTimeout,
            Action<SimpleRpcGrainContext>? onDeactivated = null)
        {
            Address = address;
            ActivationServices = new RpcActivationServiceProvider(serviceProvider);
            _logger = logger;
            _deactivationTimeout = deactivationTimeout > TimeSpan.Zero ? deactivationTimeout : Timeout.InfiniteTimeSpan;
            _onDeactivated = onDeactivated;
            _grainClassMap = serviceProvider.GetRequiredRpcService<GrainClassMap>();

            _logger.LogDebug("[SimpleRpcGrainContext] Creating grain context for GrainType: {GrainType}", grainType);

            // Get the grain class for this type
            if (!_grainClassMap.TryGetGrainClass(grainType, out var grainClass))
            {
                _logger.LogError("[SimpleRpcGrainContext] Could not find grain class for grain type {GrainType}", grainType);
                throw new InvalidOperationException($"Could not find grain class for grain type {grainType}");
            }

            _isReentrant = grainClass.IsDefined(typeof(ReentrantAttribute), inherit: true);

            // Create the grain instance using dependency injection, with this context installed
            // as the ambient RuntimeContext so the Grain base constructor picks up its
            // GrainContext and IGrainRuntime the same way it does under Orleans.
            // RuntimeContext is Orleans-internal; access goes through the audited
            // OrleansInternals accessor shim (verified at server startup).
            try
            {
                Granville.Rpc.Runtime.OrleansInternals.SetExecutionContext(this, out var originalContext);
                try
                {
                    GrainInstance = ActivatorUtilities.CreateInstance(ActivationServices, grainClass);
                }
                finally
                {
                    Granville.Rpc.Runtime.OrleansInternals.ResetExecutionContext(originalContext);
                }

                if (GrainInstance == null)
                {
                    throw new InvalidOperationException($"Failed to create grain instance - ActivatorUtilities returned null for {grainClass.Name}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[SimpleRpcGrainContext] Failed to create grain instance of type {GrainClass}: {ErrorMessage}", grainClass?.Name ?? "unknown", ex.Message);
                throw;
            }
        }

        public GrainAddress Address { get; }

        public GrainId GrainId => Address.GrainId;

        public object GrainInstance { get; }

        public ActivationId ActivationId => Address.ActivationId;

        public bool IsValid
        {
            get
            {
                lock (_lock)
                {
                    return _state is ActivationState.Activating or ActivationState.Active;
                }
            }
        }

        public IServiceProvider ActivationServices { get; }

        public IGrainLifecycle ObservableLifecycle => new NoOpGrainLifecycle();

        public IWorkItemScheduler Scheduler => throw new NotSupportedException("Scheduler not supported in RPC mode");

        public GrainReference GrainReference => throw new NotSupportedException("GrainReference not supported in RPC mode");

        /// <summary>
        /// Completes when this activation has fully deactivated (in-flight turns drained and
        /// <see cref="IGrainBase.OnDeactivateAsync"/> finished), or when activation failed.
        /// </summary>
        public Task Deactivated => _deactivatedTcs.Task;

        /// <summary>
        /// True once this activation can no longer accept work (deactivating, deactivated, or
        /// failed activation). Callers should await <see cref="Deactivated"/> and create a
        /// replacement activation.
        /// </summary>
        internal bool IsTerminated
        {
            get
            {
                lock (_lock)
                {
                    return _state is ActivationState.Deactivating or ActivationState.Deactivated or ActivationState.Invalid;
                }
            }
        }

        /// <summary>
        /// Runs <see cref="IGrainBase.OnActivateAsync"/> exactly once; every caller awaits the
        /// same task. Must complete before the activation accepts turns. On failure the state
        /// becomes <see cref="ActivationState.Invalid"/> and the exception propagates to all
        /// waiting callers.
        /// </summary>
        internal Task EnsureActivatedAsync(CancellationToken cancellationToken)
        {
            Task activationTask;
            lock (_lock)
            {
                // The single-flight activation task is shared by every racing caller, so it must
                // not observe any one caller's cancellation token: cancelling the first caller
                // would cancel OnActivateAsync for all of them. A caller's token bounds only that
                // caller's wait.
                activationTask = _activationTask ??= ActivateCoreAsync();
            }

            return cancellationToken.CanBeCanceled
                ? activationTask.WaitAsync(cancellationToken)
                : activationTask;
        }

        private async Task ActivateCoreAsync()
        {
            // Started under _lock: yield so no user code runs while the lock is held.
            await Task.Yield();

            try
            {
                if (GrainInstance is IGrainBase grainBase)
                {
                    await grainBase.OnActivateAsync(CancellationToken.None).ConfigureAwait(false);
                }

                lock (_lock)
                {
                    _activated = true;
                    if (_state == ActivationState.Activating)
                    {
                        _state = ActivationState.Active;
                    }

                    _lastActivityTimestamp = Environment.TickCount64;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "OnActivateAsync failed for grain {GrainId}", GrainId);
                lock (_lock)
                {
                    _state = ActivationState.Invalid;
                }

                _deactivatedTcs.TrySetResult();
                throw;
            }
        }

        /// <summary>
        /// Executes the invokable against this activation under the per-activation gate.
        /// Returns false when the activation is no longer accepting work (lost a race with
        /// deactivation) — the caller should wait for <see cref="Deactivated"/> and retry on a
        /// fresh activation. Grain exceptions are captured into the returned
        /// <see cref="Response"/>, matching Orleans' response semantics.
        /// </summary>
        internal bool TryBeginInvoke(IInvokable invokable, out Task<Response> responseTask)
        {
            var interleaves = _isReentrant || MethodAlwaysInterleaves(invokable.GetMethod());

            lock (_lock)
            {
                if (_state != ActivationState.Active)
                {
                    responseTask = null!;
                    return false;
                }

                _inFlightTurns++;
                _lastActivityTimestamp = Environment.TickCount64;

                if (!interleaves)
                {
                    // Chain onto the previous turn. ContinueWith (without ExecuteSynchronously)
                    // never inlines the turn body under this lock, and ExecuteTurnAsync never
                    // faults, so a failed turn cannot poison the chain.
                    var turn = _tail.ContinueWith(
                        (_, state) => ((SimpleRpcGrainContext)state!).ExecuteTurnAsync(invokable),
                        this,
                        CancellationToken.None,
                        TaskContinuationOptions.None,
                        TaskScheduler.Default).Unwrap();
                    _tail = turn;
                    responseTask = turn;
                    return true;
                }
            }

            // Reentrant / AlwaysInterleave: run outside the chain (and outside the lock). The
            // in-flight count still holds off idle collection and deactivation.
            responseTask = ExecuteTurnAsync(invokable);
            return true;
        }

        private async Task<Response> ExecuteTurnAsync(IInvokable invokable)
        {
            try
            {
                // Generated invokables catch grain exceptions and return an ExceptionResponse,
                // so grain failures propagate to the client as typed exceptions.
                return await invokable.Invoke().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Response.FromException(ex);
            }
            finally
            {
                OnTurnCompleted();
            }
        }

        private void OnTurnCompleted()
        {
            lock (_lock)
            {
                _inFlightTurns--;
                _lastActivityTimestamp = Environment.TickCount64;
                if (_inFlightTurns == 0)
                {
                    _drainedTcs?.TrySetResult();
                }
            }
        }

        private static bool MethodAlwaysInterleaves(MethodInfo? method)
        {
            if (method is null)
            {
                return false;
            }

            return AlwaysInterleaveCache.GetOrAdd(
                method,
                static m => m.IsDefined(typeof(AlwaysInterleaveAttribute), inherit: true));
        }

        /// <summary>
        /// Deactivates this activation if it has been idle (no in-flight or queued turns) for at
        /// least <paramref name="idleAge"/>. The check-and-transition is atomic, so no new turn
        /// can start once collection has been decided.
        /// </summary>
        internal bool TryDeactivateIfIdle(TimeSpan idleAge, DeactivationReason reason)
        {
            lock (_lock)
            {
                if (_state != ActivationState.Active || _inFlightTurns > 0)
                {
                    return false;
                }

                if (Environment.TickCount64 - _lastActivityTimestamp < idleAge.TotalMilliseconds)
                {
                    return false;
                }

                StartDeactivatingLocked(reason, CancellationToken.None);
                return true;
            }
        }

        public void Activate(Dictionary<string, object> requestContext, CancellationToken cancellationToken = default)
        {
            // Activation is driven by RpcCatalog via EnsureActivatedAsync.
            _ = EnsureActivatedAsync(cancellationToken);
        }

        public void Deactivate(DeactivationReason reason, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (_state is ActivationState.Deactivating or ActivationState.Deactivated or ActivationState.Invalid)
                {
                    return;
                }

                StartDeactivatingLocked(reason, cancellationToken);
            }
        }

        private void StartDeactivatingLocked(DeactivationReason reason, CancellationToken cancellationToken)
        {
            _state = ActivationState.Deactivating;
            var drainTail = _tail;
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _drainedTcs = drained;
            if (_inFlightTurns == 0)
            {
                drained.TrySetResult();
            }

            _ = DeactivateCoreAsync(drainTail, drained.Task, reason, cancellationToken);
        }

        private async Task DeactivateCoreAsync(Task drainTail, Task drained, DeactivationReason reason, CancellationToken cancellationToken)
        {
            // Started under _lock: yield so no user code runs while the lock is held.
            await Task.Yield();

            try
            {
                // If activation is still in progress, let it settle first.
                var activationTask = _activationTask;
                if (activationTask is not null)
                {
                    try
                    {
                        await activationTask.ConfigureAwait(false);
                    }
                    catch
                    {
                        // Activation failure is reported to the activation's callers.
                    }
                }

                // A parked async-enumerable poll is an in-flight [AlwaysInterleave] turn.
                // Wake it before waiting for the turn drain so deactivation is not delayed by
                // the full long-poll interval. The extension only signals here; it retains and
                // disposes the enumerators after the drain below, preserving legal async-
                // iterator teardown and the no-overlap activation guarantee.
                RpcAsyncEnumerableGrainExtension? asyncEnumerableExtension;
                lock (_lock)
                {
                    asyncEnumerableExtension = _asyncEnumerableExtension;
                }

                // During server shutdown the transport closing is the externally observable
                // event: active streams must fault as RpcConnectionLostException, not win the
                // race with a synthetic EnumerationAborted response. Keep the wake-up for
                // activation-level deactivation, where the connection remains usable.
                if (reason.ReasonCode != DeactivationReasonCode.ShuttingDown)
                {
                    asyncEnumerableExtension?.BeginDeactivation();
                }

                // Drain: queued turns (the chain never faults) plus interleaved in-flight turns.
                // The drain is deliberately unbounded: abandoning a live turn would let a
                // successor activation overlap the still-running predecessor and would run
                // OnDeactivateAsync over an in-flight turn, breaking "at most one live
                // activation per grain id" and "OnDeactivateAsync after in-flight turns
                // complete". A turn that never completes therefore delays the successor
                // indefinitely (the same accepted exposure as the absence of a turn timeout);
                // server shutdown bounds its own wait in RpcCatalog.OnStop instead.
                var drainWork = Task.WhenAll(drainTail, drained);
                try
                {
                    await drainWork.WaitAsync(_deactivationTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _logger.LogWarning(
                        "Deactivation of grain {GrainId} still has in-flight turns after {Timeout}; waiting for them to complete",
                        GrainId, _deactivationTimeout);
                    await drainWork.ConfigureAwait(false);
                }

                // Tear down live async-enumerable enumerations after the turn drain and
                // before OnDeactivateAsync, so streaming producers stop before the grain's
                // teardown hook runs. Same never-abandon discipline as turns and the hook:
                // a producer that ignores cancellation delays deactivation (and any
                // successor) rather than being overlapped by it.
                if (asyncEnumerableExtension is not null)
                {
                    var teardown = asyncEnumerableExtension.DisposeAsync().AsTask();
                    try
                    {
                        await teardown.WaitAsync(_deactivationTimeout).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        _logger.LogWarning(
                            "Async-enumerable teardown for grain {GrainId} still running after {Timeout}; waiting for it to complete",
                            GrainId, _deactivationTimeout);
                        await teardown.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Async-enumerable teardown failed for grain {GrainId}", GrainId);
                    }
                }

                if (_activated && GrainInstance is IGrainBase grainBase)
                {
                    // OnDeactivateAsync gets its own DeactivationTimeout budget (linked to the
                    // trigger's token) as a cooperative cancellation signal, but — like the
                    // drain above — it is never abandoned: completing Deactivated while the hook
                    // still runs would remove the catalog entry and let a successor activation
                    // overlap the detached hook, breaking "at most one live activation per grain
                    // id" (validation-2 V2-1). A hook that ignores the token delays the
                    // successor until it finishes; server shutdown stays bounded by
                    // RpcCatalog.OnStop's wait, not by abandoning the hook.
                    using var hookCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    hookCts.CancelAfter(_deactivationTimeout);
                    try
                    {
                        var hookTask = grainBase.OnDeactivateAsync(reason, hookCts.Token);
                        try
                        {
                            await hookTask.WaitAsync(_deactivationTimeout).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            _logger.LogWarning(
                                "OnDeactivateAsync for grain {GrainId} is still running after {Timeout}; waiting for it to complete",
                                GrainId, _deactivationTimeout);
                            await hookTask.ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "OnDeactivateAsync failed for grain {GrainId}", GrainId);
                    }
                }
            }
            finally
            {
                lock (_lock)
                {
                    _state = ActivationState.Deactivated;
                }

                _deactivatedTcs.TrySetResult();
                _onDeactivated?.Invoke(this);
            }
        }

        public object? GetComponent(Type componentType)
        {
            ArgumentNullException.ThrowIfNull(componentType);

            if (componentType.IsInstanceOfType(GrainInstance))
            {
                return GrainInstance;
            }

            // IAsyncEnumerable-returning grain methods: the generated extension invokables
            // (StartEnumeration/MoveNext/DisposeAsync) bind via
            // holder.GetComponent<IAsyncEnumerableGrainExtension>(). Surface a per-activation
            // extension; it is torn down during deactivation, after in-flight turns drain.
            if (componentType == typeof(IAsyncEnumerableGrainExtension))
            {
                return GetOrCreateAsyncEnumerableExtension();
            }

            return ActivationServices.GetService(componentType);
        }

        public TComponent? GetComponent<TComponent>() where TComponent : class
            => (TComponent?)GetComponent(typeof(TComponent));

        private RpcAsyncEnumerableGrainExtension GetOrCreateAsyncEnumerableExtension()
        {
            lock (_lock)
            {
                return _asyncEnumerableExtension ??= new RpcAsyncEnumerableGrainExtension(
                    this,
                    ActivationServices.GetRequiredService<IOptions<RpcServerOptions>>().Value,
                    _logger);
            }
        }

        public void SetComponent<TComponent>(TComponent instance) where TComponent : class
        {
            // No-op in RPC mode
        }

        public void ReceiveMessage(object message)
        {
            throw new NotSupportedException("Direct message receiving not supported in RPC mode");
        }

        public void Rehydrate(IRehydrationContext context)
        {
            // No-op in RPC mode
        }

        public void Migrate(Dictionary<string, object> requestContext, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Migration not supported in RPC mode");
        }

        public object GetTarget() => GrainInstance;

        public TTarget GetTarget<TTarget>() where TTarget : class => (TTarget)GetTarget();

        public bool Equals(IGrainContext other) => ReferenceEquals(this, other);
    }

    /// <summary>
    /// No-op implementation of IGrainLifecycle for RPC mode.
    /// </summary>
    internal class NoOpGrainLifecycle : IGrainLifecycle
    {
        public IDisposable Subscribe<T>(string observerName, int stage, ILifecycleObserver observer) where T : ILifecycleObservable
        {
            return new NoOpDisposable();
        }

        public IDisposable Subscribe(string observerName, int stage, ILifecycleObserver observer)
        {
            return new NoOpDisposable();
        }

        public Task OnStart(CancellationToken ct = default) => Task.CompletedTask;

        public Task OnStop(CancellationToken ct = default) => Task.CompletedTask;

        public void AddMigrationParticipant(IGrainMigrationParticipant participant)
        {
            // No-op
        }

        public void RemoveMigrationParticipant(IGrainMigrationParticipant participant)
        {
            // No-op
        }

        public List<IGrainMigrationParticipant> GetMigrationParticipants() => new List<IGrainMigrationParticipant>();
    }

    internal class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
