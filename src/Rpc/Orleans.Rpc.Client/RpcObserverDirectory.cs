using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Granville.Rpc.Configuration;
using Granville.Rpc.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.CodeGeneration;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization.Invocation;

namespace Granville.Rpc;

/// <summary>
/// Owns client-local observer implementations and their bounded ordered dispatch queues.
/// </summary>
internal sealed class RpcObserverDirectory
{
    private readonly ConcurrentDictionary<GrainId, Entry> _entries = new();
    private readonly GrainReferenceActivator _referenceActivator;
    private readonly GrainInterfaceTypeResolver _interfaceTypeResolver;
    private readonly RpcClientOptions _options;
    private readonly ILogger<RpcObserverDirectory> _logger;
    private readonly object _lifecycleLock = new();
    private bool _stopped;

    public RpcObserverDirectory(
        GrainReferenceActivator referenceActivator,
        GrainInterfaceTypeResolver interfaceTypeResolver,
        IOptions<RpcClientOptions> options,
        ILogger<RpcObserverDirectory> logger)
    {
        _referenceActivator = referenceActivator ?? throw new ArgumentNullException(nameof(referenceActivator));
        _interfaceTypeResolver = interfaceTypeResolver ?? throw new ArgumentNullException(nameof(interfaceTypeResolver));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal int Count => _entries.Count;

    public TObserver Create<TObserver>(IGrainObserver implementation)
        where TObserver : IGrainObserver
    {
        ArgumentNullException.ThrowIfNull(implementation);
        var observerInterface = typeof(TObserver);
        ValidateObserverInterface(observerInterface);

        if (!observerInterface.IsInstanceOfType(implementation))
        {
            throw new ArgumentException(
                $"Observer implementation type '{implementation.GetType().FullName}' does not implement '{observerInterface.FullName}'.",
                nameof(implementation));
        }

        if (implementation is Grain or GrainReference)
        {
            throw new ArgumentException(
                "CreateObjectReference requires a client-local observer implementation, not a grain or an existing grain reference.",
                nameof(implementation));
        }

        var interfaceType = _interfaceTypeResolver.GetGrainInterfaceType(observerInterface);
        lock (_lifecycleLock)
        {
            if (_stopped)
            {
                throw new ObjectDisposedException(nameof(RpcObserverDirectory), "The RPC client observer directory has stopped.");
            }

            var observerId = RpcObserverId.Create(_options.ClientId);
            var entry = new Entry(
                observerId,
                interfaceType,
                observerInterface,
                implementation,
                _options.MaxPendingObserverCallbacks,
                _logger);
            if (!_entries.TryAdd(observerId, entry))
            {
                throw new InvalidOperationException($"Failed to register newly-created observer id {observerId}.");
            }

            try
            {
                return (TObserver)(object)_referenceActivator.CreateReference(observerId, interfaceType);
            }
            catch
            {
                _entries.TryRemove(observerId, out _);
                entry.Stop();
                throw;
            }
        }
    }

    public GrainId Delete<TObserver>(IGrainObserver observerReference)
        where TObserver : IGrainObserver
    {
        ArgumentNullException.ThrowIfNull(observerReference);
        var observerInterface = typeof(TObserver);
        ValidateObserverInterface(observerInterface);

        if (observerReference is not GrainReference reference)
        {
            throw new ArgumentException(
                "DeleteObjectReference requires the reference returned by CreateObjectReference, not the original observer implementation.",
                nameof(observerReference));
        }

        if (!RpcObserverId.IsOwnedBy(reference.GrainId, _options.ClientId))
        {
            throw new ArgumentException(
                $"Observer reference {reference.GrainId} is not owned by RPC client '{_options.ClientId}'.",
                nameof(observerReference));
        }

        var expectedInterface = _interfaceTypeResolver.GetGrainInterfaceType(observerInterface);
        if (!reference.InterfaceType.Equals(expectedInterface))
        {
            throw new ArgumentException(
                $"Observer reference {reference.GrainId} has interface '{reference.InterfaceType}', not '{expectedInterface}'.",
                nameof(observerReference));
        }

        if (!_entries.TryRemove(reference.GrainId, out var entry)
            || !entry.InterfaceType.Equals(expectedInterface))
        {
            throw new ArgumentException(
                $"Observer reference {reference.GrainId} is foreign, dead, or has already been deleted.",
                nameof(observerReference));
        }

        entry.Stop();
        return reference.GrainId;
    }

    public bool TryGet(GrainId observerId, out Entry? entry, out string rejectionReason)
    {
        if (!_entries.TryGetValue(observerId, out entry))
        {
            rejectionReason = $"Observer id {observerId} is not registered or has been deleted.";
            return false;
        }

        if (!entry.HasLiveTarget)
        {
            _entries.TryRemove(new KeyValuePair<GrainId, Entry>(observerId, entry));
            entry.Stop();
            rejectionReason = $"Observer id {observerId} no longer has a live local target.";
            entry = null;
            return false;
        }

        rejectionReason = string.Empty;
        return true;
    }

    public GrainId[] GetLiveObserverIds()
    {
        var result = new List<GrainId>(_entries.Count);
        foreach (var pair in _entries)
        {
            if (pair.Value.HasLiveTarget)
            {
                result.Add(pair.Key);
            }
            else if (_entries.TryRemove(pair.Key, out var removed))
            {
                removed.Stop();
            }
        }

        return result.ToArray();
    }

    public async Task StopAsync()
    {
        Entry[] entries;
        lock (_lifecycleLock)
        {
            if (_stopped)
            {
                entries = _entries.Values.ToArray();
            }
            else
            {
                _stopped = true;
                entries = _entries.Values.ToArray();
                _entries.Clear();
                foreach (var entry in entries)
                {
                    entry.Stop();
                }
            }
        }

        await Task.WhenAll(entries.Select(entry => entry.Completion)).ConfigureAwait(false);
    }

    private static void ValidateObserverInterface(Type observerInterface)
    {
        if (!observerInterface.IsInterface || !typeof(IGrainObserver).IsAssignableFrom(observerInterface))
        {
            throw new ArgumentException(
                $"'{observerInterface.FullName}' must be an interface assignable to {nameof(IGrainObserver)}.",
                nameof(observerInterface));
        }

        foreach (var method in observerInterface.GetMethods())
        {
            if (method.ReturnType != typeof(void))
            {
                throw new NotSupportedException(
                    $"RPC observer method '{observerInterface.FullName}.{method.Name}' returns '{method.ReturnType}'. " +
                    "IGrainObserver callbacks must return void and are always one-way.");
            }
        }
    }

    internal sealed class Entry
    {
        private readonly WeakReference<IGrainObserver> _target;
        private readonly int _capacity;
        private readonly ILogger _logger;
        private readonly object _queueLock = new();
        private readonly Queue<IInvokable> _queue = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _processing;
        private bool _stopped;
        private int _pendingCount;

        public Entry(
            GrainId observerId,
            GrainInterfaceType interfaceType,
            Type observerInterface,
            IGrainObserver target,
            int capacity,
            ILogger logger)
        {
            ObserverId = observerId;
            InterfaceType = interfaceType;
            ObserverInterface = observerInterface;
            _target = new WeakReference<IGrainObserver>(target);
            _capacity = capacity;
            _logger = logger;
        }

        public GrainId ObserverId { get; }
        public GrainInterfaceType InterfaceType { get; }
        public Type ObserverInterface { get; }
        public bool HasLiveTarget => _target.TryGetTarget(out _);
        public Task Completion => _completion.Task;

        public bool TryEnqueue(IInvokable invokable)
        {
            lock (_queueLock)
            {
                if (_stopped || _pendingCount >= _capacity)
                {
                    return false;
                }

                _queue.Enqueue(invokable);
                _pendingCount++;
                if (!_processing)
                {
                    _processing = true;
                    _ = Task.Run(ProcessQueueAsync);
                }

                return true;
            }
        }

        public void Stop()
        {
            lock (_queueLock)
            {
                if (_stopped)
                {
                    return;
                }

                _stopped = true;
                while (_queue.TryDequeue(out var pending))
                {
                    _pendingCount--;
                    pending.Dispose();
                }

                if (!_processing)
                {
                    _completion.TrySetResult();
                }
            }
        }

        private async Task ProcessQueueAsync()
        {
            while (true)
            {
                IInvokable invokable;
                lock (_queueLock)
                {
                    if (_stopped || !_queue.TryDequeue(out invokable!))
                    {
                        _processing = false;
                        if (_stopped)
                        {
                            _completion.TrySetResult();
                        }

                        return;
                    }
                }

                try
                {
                    if (!_target.TryGetTarget(out var target))
                    {
                        _logger.LogError("Observer target {ObserverId} was collected before its callback could execute", ObserverId);
                        continue;
                    }

                    invokable.SetTarget(new ObserverTargetHolder(target));
                    var response = await invokable.Invoke().ConfigureAwait(false);
                    try
                    {
                        response.ThrowIfExceptionResponse();
                    }
                    finally
                    {
                        response.Dispose();
                    }
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Observer callback for {ObserverId} threw; continuing its callback queue", ObserverId);
                }
                finally
                {
                    invokable.Dispose();
                    lock (_queueLock)
                    {
                        _pendingCount--;
                    }
                }
            }
        }

        private sealed class ObserverTargetHolder : ITargetHolder
        {
            private readonly IGrainObserver _target;

            public ObserverTargetHolder(IGrainObserver target) => _target = target;

            public object GetTarget() => _target;

            public object? GetComponent(Type componentType) => null;

            public TTarget? GetTarget<TTarget>() where TTarget : class => _target as TTarget;

            public TComponent? GetComponent<TComponent>() where TComponent : class => null;
        }
    }
}
