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
                _logger,
                RemoveCollectedEntry);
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

    public Task StopAsync()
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

        // User observer methods cannot be cancelled safely. Stop invalidates every queued/not-yet-
        // started callback immediately, but it must not make host shutdown depend on a callback
        // which is already executing application code.
        return Task.CompletedTask;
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
            if (!IsSupportedObserverReturnType(method.ReturnType))
            {
                throw new NotSupportedException(
                    $"RPC observer method '{observerInterface.FullName}.{method.Name}' returns '{method.ReturnType}'. " +
                    "IGrainObserver callbacks must return void, Task, Task<T>, ValueTask, or ValueTask<T>.");
            }
        }
    }

    internal static bool IsSupportedObserverReturnType(Type returnType)
        => returnType == typeof(void)
            || returnType == typeof(Task)
            || returnType == typeof(ValueTask)
            || (returnType.IsGenericType
                && (returnType.GetGenericTypeDefinition() == typeof(Task<>)
                    || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)));

    private void RemoveCollectedEntry(Entry entry)
    {
        if (_entries.TryRemove(new KeyValuePair<GrainId, Entry>(entry.ObserverId, entry)))
        {
            entry.Stop();
        }
    }

    internal sealed class Entry
    {
        private readonly WeakReference<IGrainObserver> _target;
        private readonly HashSet<Type> _allowedInvokableTypes;
        private readonly HashSet<MethodInfo> _allowedMethods;
        private readonly int _capacity;
        private readonly ILogger _logger;
        private readonly object _queueLock = new();
        private readonly Queue<ObserverWorkItem> _queue = new();
        private readonly Action<Entry> _targetUnavailable;
        private bool _processing;
        private bool _stopped;
        private int _pendingCount;

        public Entry(
            GrainId observerId,
            GrainInterfaceType interfaceType,
            Type observerInterface,
            IGrainObserver target,
            int capacity,
            ILogger logger,
            Action<Entry> targetUnavailable)
        {
            ObserverId = observerId;
            InterfaceType = interfaceType;
            ObserverInterface = observerInterface;
            _target = new WeakReference<IGrainObserver>(target);
            _allowedInvokableTypes = GetAllowedInvokableTypes(observerInterface);
            _allowedMethods = observerInterface.GetMethods().ToHashSet();
            if (_allowedInvokableTypes.Count == 0)
            {
                throw new InvalidOperationException(
                    $"No Orleans-generated invokable types were found for observer interface '{observerInterface.FullName}'.");
            }
            _capacity = capacity;
            _logger = logger;
            _targetUnavailable = targetUnavailable;
        }

        public GrainId ObserverId { get; }
        public GrainInterfaceType InterfaceType { get; }
        public Type ObserverInterface { get; }
        public bool HasLiveTarget => _target.TryGetTarget(out _);
        public bool IsAllowedInvokable(IInvokable invokable, MethodInfo method)
        {
            var invokableType = invokable.GetType();
            if (invokableType.IsConstructedGenericType)
            {
                invokableType = invokableType.GetGenericTypeDefinition();
            }

            return _allowedInvokableTypes.Contains(invokableType)
                && _allowedMethods.Contains(method);
        }

        public ObserverEnqueueResult TryEnqueue(
            IInvokable invokable,
            Action<RpcObserverRejectionKind, string>? reject = null,
            Func<Response, Task>? complete = null)
        {
            lock (_queueLock)
            {
                if (_stopped)
                {
                    return ObserverEnqueueResult.Stopped;
                }

                if (_pendingCount >= _capacity)
                {
                    return ObserverEnqueueResult.Full;
                }

                _queue.Enqueue(new ObserverWorkItem(invokable, reject, complete));
                _pendingCount++;
                if (!_processing)
                {
                    _processing = true;
                    _ = Task.Run(ProcessQueueAsync);
                }

                return ObserverEnqueueResult.Accepted;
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
                    pending.Reject?.Invoke(
                        RpcObserverRejectionKind.ClientStopped,
                        $"Observer callback for {ObserverId} was cancelled because its local reference was deleted or the client stopped.");
                    pending.Invokable.Dispose();
                }

            }
        }

        private async Task ProcessQueueAsync()
        {
            while (true)
            {
                ObserverWorkItem workItem;
                lock (_queueLock)
                {
                    if (_stopped || !_queue.TryDequeue(out workItem!))
                    {
                        _processing = false;
                        return;
                    }
                }

                var invokable = workItem.Invokable;

                try
                {
                    IGrainObserver? target;
                    lock (_queueLock)
                    {
                        if (_stopped)
                        {
                            workItem.Reject?.Invoke(
                                RpcObserverRejectionKind.ClientStopped,
                                $"Observer callback for {ObserverId} was cancelled because its local reference was deleted or the client stopped.");
                            continue;
                        }

                        _target.TryGetTarget(out target);
                    }

                    if (target is null)
                    {
                        var reason = $"Observer target {ObserverId} was collected before its callback could execute.";
                        _logger.LogError("{Reason}", reason);
                        _targetUnavailable(this);
                        workItem.Reject?.Invoke(RpcObserverRejectionKind.UnknownTarget, reason);
                        continue;
                    }

                    // SetTarget can run user-supplied invokable code. Do it outside the queue
                    // lock, then recheck lifetime under the lock immediately before committing
                    // the callback start. Delete/Stop which wins during preparation prevents
                    // Invoke; one which loses this linearization race observes an already-started
                    // callback and does not wait for user code to return.
                    invokable.SetTarget(new ObserverTargetHolder(target));
                    lock (_queueLock)
                    {
                        if (_stopped)
                        {
                            workItem.Reject?.Invoke(
                                RpcObserverRejectionKind.ClientStopped,
                                $"Observer callback for {ObserverId} was cancelled because its local reference was deleted or the client stopped.");
                            continue;
                        }
                    }

                    Response response;
                    try
                    {
                        response = await invokable.Invoke().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        response = Response.FromException(exception);
                    }

                    try
                    {
                        if (workItem.Complete is null)
                        {
                            response.ThrowIfExceptionResponse();
                        }
                        else
                        {
                            try
                            {
                                response.ThrowIfExceptionResponse();
                            }
                            catch (Exception exception)
                            {
                                _logger.LogError(exception, "Observer callback for {ObserverId} threw; returning its failure to the caller", ObserverId);
                            }

                            await workItem.Complete(response).ConfigureAwait(false);
                        }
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

        internal enum ObserverEnqueueResult
        {
            Accepted,
            Full,
            Stopped
        }

        private sealed record ObserverWorkItem(
            IInvokable Invokable,
            Action<RpcObserverRejectionKind, string>? Reject,
            Func<Response, Task>? Complete);

        private static HashSet<Type> GetAllowedInvokableTypes(Type observerInterface)
        {
            var result = new HashSet<Type>();
            Type[] assemblyTypes;
            try
            {
                assemblyTypes = observerInterface.Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                assemblyTypes = exception.Types.Where(type => type is not null).Cast<Type>().ToArray();
            }

            foreach (var type in assemblyTypes)
            {
                if (type.IsAbstract || !typeof(IInvokable).IsAssignableFrom(type))
                {
                    continue;
                }

                var generatedByOrleans = type.CustomAttributes.Any(attribute =>
                    attribute.AttributeType.FullName == "System.CodeDom.Compiler.GeneratedCodeAttribute"
                    && attribute.ConstructorArguments.Count > 0
                    && string.Equals(attribute.ConstructorArguments[0].Value as string, "OrleansCodeGen", StringComparison.Ordinal));
                var aliasesObserverInterface = type.GetCustomAttributes<CompoundTypeAliasAttribute>().Any(attribute =>
                    attribute.Components.Length >= 3
                    && string.Equals(attribute.Components[0] as string, "inv", StringComparison.Ordinal)
                    && attribute.Components[2] is Type interfaceType
                    && (interfaceType == observerInterface
                        || (observerInterface.IsConstructedGenericType
                            && interfaceType == observerInterface.GetGenericTypeDefinition())));
                if (generatedByOrleans && aliasesObserverInterface)
                {
                    result.Add(type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type);
                }
            }

            return result;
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
