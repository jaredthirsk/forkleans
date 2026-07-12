#nullable enable
using System;
using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Core;
using Orleans.Runtime;
using Orleans.Timers;
using Granville.Rpc.Hosting;

namespace Granville.Rpc
{
    /// <summary>
    /// <see cref="IGrainRuntime"/> implementation for RPC mode. Orleans' own
    /// <c>GrainRuntime</c> validates every call against the thread-static
    /// <c>RuntimeContext</c>, an invariant only the Orleans scheduler maintains across await
    /// points; the RPC server deliberately has no scheduler, so grain-facing APIs
    /// (<see cref="Grain.DeactivateOnIdle"/>, <see cref="IGrainRuntime.GrainFactory"/>, ...)
    /// operate on the grain's own context instead.
    /// Dependencies are resolved lazily (not constructor-injected): this runtime is
    /// instantiated during the first grain activation, and grains that never touch
    /// <see cref="GrainFactory"/> or <see cref="TimerRegistry"/> should not force those
    /// dependency graphs to be constructed.
    /// </summary>
    internal sealed class RpcGrainRuntime : IGrainRuntime
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly Lazy<SiloAddress> _siloAddress;
        private readonly Lazy<IGrainFactory> _grainFactory;

        public RpcGrainRuntime(IServiceProvider serviceProvider, TimeProvider timeProvider)
        {
            _serviceProvider = serviceProvider;
            TimeProvider = timeProvider;
            _siloAddress = new Lazy<SiloAddress>(() => serviceProvider.GetRequiredRpcService<ILocalSiloDetails>().SiloAddress);
            _grainFactory = new Lazy<IGrainFactory>(() => serviceProvider.GetRequiredService<RpcGrainFactory>());
        }

        public string SiloIdentity => SiloAddress.ToString();

        public SiloAddress SiloAddress => _siloAddress.Value;

        public IGrainFactory GrainFactory => _grainFactory.Value;

        // Orleans' TimerRegistry is internal and its timers could not fire under RPC's
        // scheduler-less contexts anyway (IGrainContext.Scheduler throws); make the gap
        // explicit instead of registering plumbing that breaks at first fire.
        public ITimerRegistry TimerRegistry
            => throw new NotSupportedException("Grain timers are not supported in RPC mode.");

        public IServiceProvider ServiceProvider => _serviceProvider;

        public TimeProvider TimeProvider { get; }

        public void DeactivateOnIdle(IGrainContext grainContext)
        {
            ArgumentNullException.ThrowIfNull(grainContext);
            grainContext.Deactivate(new(DeactivationReasonCode.ApplicationRequested, $"{nameof(DeactivateOnIdle)} was called."));
        }

        public void DelayDeactivation(IGrainContext grainContext, TimeSpan timeSpan)
        {
            throw new NotSupportedException("DelayDeactivation is not supported in RPC mode");
        }

        public IStorage<TGrainState> GetStorage<TGrainState>(IGrainContext grainContext)
        {
            throw new NotSupportedException("Grain persistence is not supported in RPC mode");
        }
    }
}
