using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization.Invocation;
using Granville.Rpc.Configuration;

namespace Granville.Rpc
{
    /// <summary>
    /// Simplified catalog for managing grain activations in RPC server.
    /// Unlike Orleans Catalog, this doesn't handle distributed activations, but it does provide
    /// the local activation guarantees: at most one live activation per grain id, lifecycle
    /// hooks (<see cref="IGrainBase.OnActivateAsync"/> / <see cref="IGrainBase.OnDeactivateAsync"/>),
    /// and idle activation collection driven by <see cref="RpcServerOptions.ActivationCollectionAge"/>.
    /// </summary>
    internal sealed class RpcCatalog : ILifecycleParticipant<IRpcServerLifecycle>, IDisposable
    {
        private readonly ILogger<RpcCatalog> _logger;
        private readonly ConcurrentDictionary<GrainId, Lazy<SimpleRpcGrainContext>> _activations;
        private readonly IServiceProvider _serviceProvider;
        private readonly RpcServerOptions _options;
        private readonly CancellationTokenSource _collectorCts = new();
        private Task? _collectorTask;
        private int _disposed;

        public IServiceProvider ServiceProvider => _serviceProvider;

        public RpcCatalog(
            ILogger<RpcCatalog> logger,
            IServiceProvider serviceProvider,
            IOptions<RpcServerOptions> options)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
            _activations = new ConcurrentDictionary<GrainId, Lazy<SimpleRpcGrainContext>>();
        }

        public void Participate(IRpcServerLifecycle lifecycle)
        {
            lifecycle.Subscribe<RpcCatalog>(
                RpcServerLifecycleStage.ActivatorsInit,
                OnInit,
                OnStop);
        }

        private Task OnInit(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Initializing RPC catalog");

            var age = _options.ActivationCollectionAge;
            if (age > TimeSpan.Zero && age != Timeout.InfiniteTimeSpan)
            {
                _collectorTask = Task.Run(() => RunActivationCollectorAsync(_collectorCts.Token), CancellationToken.None);
            }
            else
            {
                _logger.LogInformation("Idle activation collection is disabled (ActivationCollectionAge={Age})", age);
            }

            return Task.CompletedTask;
        }

        private async Task OnStop(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Stopping RPC catalog");

            _collectorCts.Cancel();
            if (_collectorTask is not null)
            {
                try
                {
                    await _collectorTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            // Deactivate all grains and wait for their OnDeactivateAsync to complete. Only the
            // wait is bounded by DeactivationTimeout — the deactivations themselves never
            // abandon in-flight turns or the OnDeactivateAsync hook. An activation abandoned by
            // this wait stays Deactivating (its Deactivated task incomplete), so no successor
            // can ever be created for it; its stuck turn or hook simply runs until process exit.
            var reason = new DeactivationReason(DeactivationReasonCode.ShuttingDown, "RPC server stopping");
            var deactivated = new List<Task>();
            foreach (var entry in _activations.Values)
            {
                if (!entry.IsValueCreated)
                {
                    continue;
                }

                var context = entry.Value;
                context.Deactivate(reason, cancellationToken);
                deactivated.Add(context.Deactivated);
            }

            var shutdownWait = _options.DeactivationTimeout > TimeSpan.Zero
                ? _options.DeactivationTimeout
                : Timeout.InfiniteTimeSpan;
            try
            {
                await Task.WhenAll(deactivated).WaitAsync(shutdownWait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning(
                    "Some grain activations had not finished deactivating after {Timeout}; abandoning the shutdown wait",
                    shutdownWait);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Shutdown was cancelled before all grain activations finished deactivating");
            }
        }

        /// <summary>
        /// Executes the invokable against the activation for <paramref name="grainId"/> under the
        /// per-activation execution gate, creating (and activating) the activation if needed.
        /// If the activation is deactivating, waits for it to finish and retries on a fresh one.
        /// </summary>
        public async Task<Response> InvokeAsync(GrainId grainId, IInvokable invokable, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                var context = await GetOrCreateActivationAsync(grainId, cancellationToken).ConfigureAwait(false);
                invokable.SetTarget(context);
                if (context.TryBeginInvoke(invokable, out var responseTask))
                {
                    return await responseTask.ConfigureAwait(false);
                }

                // Lost a race with deactivation: wait for the predecessor to fully deactivate,
                // drop it, and retry on a successor activation. This preserves "at most one live
                // activation per grain id" with no overlap between OnDeactivateAsync and the
                // successor's OnActivateAsync.
                await context.Deactivated.ConfigureAwait(false);
                TryRemoveActivation(grainId, context);
            }
        }

        /// <summary>
        /// Gets or creates a grain activation for RPC. The returned context has completed
        /// <see cref="IGrainBase.OnActivateAsync"/>. Activation is single-flight per grain id;
        /// a failed activation is removed so the next request attempts a fresh one.
        /// </summary>
        public async Task<SimpleRpcGrainContext> GetOrCreateActivationAsync(GrainId grainId, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                var entry = _activations.GetOrAdd(
                    grainId,
                    static (id, catalog) => new Lazy<SimpleRpcGrainContext>(() => catalog.CreateActivation(id)),
                    this);

                SimpleRpcGrainContext context;
                try
                {
                    context = entry.Value;
                    await context.EnsureActivatedAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Only this caller's wait was cancelled; the shared single-flight activation
                    // may still be in progress and succeed for other callers. Removing the entry
                    // here would let a later request create a second live activation for the
                    // grain id while this one is still activating. Unreachable today (every RPC
                    // entry point passes CancellationToken.None) — guarded for any future
                    // per-request token (validation-1 F3 / validation-2 note).
                    throw;
                }
                catch
                {
                    _activations.TryRemove(new KeyValuePair<GrainId, Lazy<SimpleRpcGrainContext>>(grainId, entry));
                    throw;
                }

                if (!context.IsTerminated)
                {
                    return context;
                }

                await context.Deactivated.ConfigureAwait(false);
                _activations.TryRemove(new KeyValuePair<GrainId, Lazy<SimpleRpcGrainContext>>(grainId, entry));
            }
        }

        private SimpleRpcGrainContext CreateActivation(GrainId grainId)
        {
            var grainType = grainId.Type;
            var activationId = ActivationId.NewId();
            var address = new GrainAddress
            {
                GrainId = grainId,
                ActivationId = activationId,
                SiloAddress = null // No silo for RPC mode
            };

            try
            {
                return new SimpleRpcGrainContext(
                    address,
                    grainType,
                    _serviceProvider,
                    _logger,
                    _options.DeactivationTimeout,
                    onDeactivated: context => TryRemoveActivation(context.GrainId, context));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to activate grain {GrainId}", grainId);
                throw;
            }
        }

        /// <summary>
        /// Removes the catalog entry for <paramref name="grainId"/> if it still maps to
        /// <paramref name="context"/> (never removes a successor activation).
        /// </summary>
        private void TryRemoveActivation(GrainId grainId, SimpleRpcGrainContext context)
        {
            if (_activations.TryGetValue(grainId, out var entry)
                && entry.IsValueCreated
                && ReferenceEquals(entry.Value, context))
            {
                _activations.TryRemove(new KeyValuePair<GrainId, Lazy<SimpleRpcGrainContext>>(grainId, entry));
            }
        }

        private async Task RunActivationCollectorAsync(CancellationToken cancellationToken)
        {
            var quantum = _options.ActivationCollectionQuantum;
            if (quantum <= TimeSpan.Zero)
            {
                quantum = RpcServerOptions.DEFAULT_ACTIVATION_COLLECTION_QUANTUM;
            }

            _logger.LogInformation(
                "Idle activation collection enabled (ActivationCollectionAge={Age}, ActivationCollectionQuantum={Quantum})",
                _options.ActivationCollectionAge, quantum);

            using var timer = new PeriodicTimer(quantum);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    CollectIdleActivations();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Idle activation collection scan failed");
                }
            }
        }

        private void CollectIdleActivations()
        {
            var age = _options.ActivationCollectionAge;
            var reason = new DeactivationReason(DeactivationReasonCode.ActivationIdle, "Idle activation collection");
            var collected = 0;
            foreach (var entry in _activations.Values)
            {
                if (!entry.IsValueCreated)
                {
                    continue;
                }

                var context = entry.Value;
                if (context.TryDeactivateIfIdle(age, reason))
                {
                    collected++;
                    _logger.LogDebug("Collecting idle activation for grain {GrainId}", context.GrainId);
                }
            }

            if (collected > 0)
            {
                _logger.LogInformation("Collected {Count} idle grain activations", collected);
            }
        }

        public void Dispose()
        {
            // The catalog is registered under multiple service types (RpcCatalog and
            // ILifecycleParticipant), so the container may dispose it more than once.
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _collectorCts.Cancel();
                _collectorCts.Dispose();
            }
        }
    }
}
