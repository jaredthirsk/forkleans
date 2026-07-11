// Fork-exit spike probe (ROADMAP 2.1 / CRITICAL-REVIEW D10).
//
// Each check exercises one category of Orleans-internal access that src/Rpc currently
// needs InternalsVisibleTo for, against STOCK Microsoft.Orleans 9.1.2 assemblies:
//
//   A. internal member on a PUBLIC type            -> [UnsafeAccessor]           (net8+)
//   B. static member on an internal static class   -> [UnsafeAccessorType]       (net10+) / reflection (net8)
//   C. construct + call members of an internal type-> [UnsafeAccessorType]       (net10+) / reflection (net8)
//   D. instance of an internal INTERFACE           -> DispatchProxy              (net8+; per-call reflection cost)
//   E. internal type registered/resolved through DI-> reflection Type + factory  (net8+)
//   F. closed-generic internal type                -> [UnsafeAccessorType] string syntax (net10+, probing viability)
//
// What NO mechanism provides (verified by compiler, not probeable at runtime):
//   - statically implementing an internal interface (class X : IRuntimeClient)   -> CS0122
//   - subclassing an internal class (class X : GrainFactory)                     -> CS0122
//   - overriding internal virtual members                                        -> CS0122
//
// Exit code = number of failed checks.

using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.CodeGeneration;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Serialization.Configuration;

var failures = 0;

void Check(string name, string mechanism, Action probe)
{
    try
    {
        probe();
        Console.WriteLine($"PASS  {name,-58} [{mechanism}]");
    }
    catch (Exception ex)
    {
        failures++;
        var root = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
        Console.WriteLine($"FAIL  {name,-58} [{mechanism}] {root.GetType().Name}: {root.Message}");
    }
}

Console.WriteLine($"Runtime: {Environment.Version}, Orleans.Core: {typeof(GrainReference).Assembly.GetName().Version} ({typeof(GrainReference).Assembly.GetName().Name})");
Console.WriteLine();

// Shared plumbing: a service provider with Orleans serialization registered, giving us the
// public types (TypeConverter, IOptions<TypeManifestOptions>, CodecProvider, CopyContextPool)
// that internal-type constructors want.
var services = new ServiceCollection();
services.AddSerializer();
services.AddSingleton<IGrainInterfaceTypeProvider, AttributeGrainInterfaceTypeProvider>();
services.AddSingleton<GrainInterfaceTypeResolver>();
await using var sp = services.BuildServiceProvider();

// ---------------------------------------------------------------------------------------------
// A. [UnsafeAccessor] — internal member of a PUBLIC type (works on net8.0)
//    src/Rpc need: GrainReference.Runtime (internal property, used by RpcGrainReferenceRuntime)
// ---------------------------------------------------------------------------------------------
Check("GrainReference.Runtime internal property getter", "UnsafeAccessor, net8+", () =>
{
    var runtime = new DummyGrainReferenceRuntime();
    var shared = new GrainReferenceShared(
        GrainType.Create("probe"), GrainInterfaceType.Create("iprobe"), 0,
        runtime, InvokeMethodOptions.None, codecProvider: null!, copyContextPool: null!, serviceProvider: sp);
    var reference = ProbeGrainReference.Create(shared, IdSpan.Create("key"));
    var observed = Accessors.GetGrainReferenceRuntime(reference);
    if (!ReferenceEquals(observed, runtime)) throw new InvalidOperationException("wrong runtime returned");
});

// ---------------------------------------------------------------------------------------------
// B. RuntimeContext (internal STATIC class in Orleans.Core.Abstractions)
//    src/Rpc need: SimpleRpcGrainContext sets the ambient context around Grain construction.
// ---------------------------------------------------------------------------------------------
Check("RuntimeContext.Set/Current/Reset via reflection", "reflection, net8+", () =>
{
    var rc = typeof(GrainReference).Assembly.GetType("Orleans.Runtime.RuntimeContext", throwOnError: true)!;
    var set = rc.GetMethod("SetExecutionContext", BindingFlags.NonPublic | BindingFlags.Static, [typeof(IGrainContext), typeof(IGrainContext).MakeByRefType()])!;
    var reset = rc.GetMethod("ResetExecutionContext", BindingFlags.NonPublic | BindingFlags.Static)!;
    var current = rc.GetProperty("Current", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

    var ctx = new DummyGrainContext();
    var args = new object?[] { ctx, null };
    set.Invoke(null, args);
    try
    {
        if (!ReferenceEquals(current.GetValue(null), ctx)) throw new InvalidOperationException("Current not set");
    }
    finally
    {
        reset.Invoke(null, [args[1]]);
    }
});

#if NET10_0_OR_GREATER
Check("RuntimeContext.Set/Current/Reset via accessor", "UnsafeAccessorType, net10", () =>
{
    var ctx = new DummyGrainContext();
    Accessors.SetExecutionContext(null, ctx, out var previous);
    try
    {
        if (!ReferenceEquals(Accessors.GetCurrentContext(null), ctx)) throw new InvalidOperationException("Current not set");
    }
    finally
    {
        Accessors.ResetExecutionContext(null, previous);
    }
});
#endif

// ---------------------------------------------------------------------------------------------
// C. Internal types: construct + call members
//    src/Rpc needs: RpcProvider (proxy-type lookup), InterfaceToImplementationMappingCache,
//    GrainFactory (constructed with an IRuntimeClient), GrainVersionManifest, MessageFactory, ...
// ---------------------------------------------------------------------------------------------
Check("RpcProvider: construct + TryGet via reflection", "reflection, net8+", () =>
{
    var rpType = typeof(GrainReferenceActivator).Assembly.GetType("Orleans.GrainReferences.RpcProvider", throwOnError: true)!;
    var provider = Activator.CreateInstance(rpType,
        sp.GetRequiredService<IOptions<TypeManifestOptions>>(),
        sp.GetRequiredService<GrainInterfaceTypeResolver>(),
        sp.GetRequiredService<Orleans.Serialization.TypeSystem.TypeConverter>())!;
    var tryGet = rpType.GetMethod("TryGet")!;
    var args = new object?[] { GrainInterfaceType.Create("iprobe"), null };
    var found = (bool)tryGet.Invoke(provider, args)!;
    if (found) throw new InvalidOperationException("unexpectedly found a proxy");
});

#if NET10_0_OR_GREATER
Check("RpcProvider: construct + TryGet via accessor", "UnsafeAccessorType, net10", () =>
{
    var provider = Accessors.NewRpcProvider(
        sp.GetRequiredService<IOptions<TypeManifestOptions>>(),
        sp.GetRequiredService<GrainInterfaceTypeResolver>(),
        sp.GetRequiredService<Orleans.Serialization.TypeSystem.TypeConverter>());
    var found = Accessors.RpcProviderTryGet(provider, GrainInterfaceType.Create("iprobe"), out _);
    if (found) throw new InvalidOperationException("unexpectedly found a proxy");
});

Check("InterfaceToImplementationMappingCache: construct via accessor", "UnsafeAccessorType, net10", () =>
{
    var cache = Accessors.NewMappingCache();
    if (cache is null) throw new InvalidOperationException("null");
    // Caveat probed here: GetOrCreate returns Dictionary<MethodInfo, Entry> where Entry is an
    // internal nested STRUCT — UnsafeAccessorType placeholders are reference-type-only, so the
    // Entry values are only reachable via reflection. See FORK-EXIT-SPIKE.md.
});
#endif

// ---------------------------------------------------------------------------------------------
// D. Instance of an internal INTERFACE (IRuntimeClient) — DispatchProxy.
//    This is the workaround for "cannot statically implement an internal interface".
// ---------------------------------------------------------------------------------------------
var runtimeClientProxyHolder = new object?[1];
Check("IRuntimeClient instance via DispatchProxy", "DispatchProxy, net8+", () =>
{
    var ircType = typeof(GrainReferenceActivator).Assembly.GetType("Orleans.Runtime.IRuntimeClient", throwOnError: true)!;
    var proxy = DispatchProxy.Create(ircType, typeof(RuntimeClientProxy));
    if (!ircType.IsInstanceOfType(proxy)) throw new InvalidOperationException("proxy does not implement IRuntimeClient");
    // Round-trip a call through the internal interface via reflection.
    var timeout = ircType.GetMethod("GetResponseTimeout")!.Invoke(proxy, null);
    if (!Equals(timeout, TimeSpan.FromSeconds(30))) throw new InvalidOperationException($"unexpected result: {timeout}");
    runtimeClientProxyHolder[0] = proxy;
});

#if NET10_0_OR_GREATER
// Composition instead of subclassing: construct Orleans' internal GrainFactory, passing an
// object through an internal-interface-typed constructor parameter.
Check("GrainFactory: construct with proxy IRuntimeClient", "UnsafeAccessorType, net10", () =>
{
    if (runtimeClientProxyHolder[0] is not { } runtimeClient) throw new InvalidOperationException("DispatchProxy check failed earlier");
    var factory = Accessors.NewGrainFactory(runtimeClient, null!, sp.GetRequiredService<GrainInterfaceTypeResolver>(), null!);
    if (factory is not Orleans.IGrainFactory) throw new InvalidOperationException("not an IGrainFactory");
});
#endif

// ---------------------------------------------------------------------------------------------
// E. Internal type as a DI registration (the DefaultRpc*Services.cs pattern):
//    register by reflection Type + factory, resolve, and consume through its PUBLIC interface.
// ---------------------------------------------------------------------------------------------
// Note: internal ctor dependency graphs DRIFT between Orleans versions (e.g. MessagingTrace
// gained a MessagingInstruments dependency in 10.x), so registering deep internal graphs this
// way is a per-release maintenance cost. The dependency-free cache below is version-stable.
Check("DI registration of internal type (mapping cache)", "reflection + DI, net8+", () =>
{
    var cacheType = typeof(GrainReferenceActivator).Assembly.GetType("Orleans.InterfaceToImplementationMappingCache", throwOnError: true)!;
    IServiceCollection s2 = new ServiceCollection();
    s2.Add(new ServiceDescriptor(cacheType, cacheType, ServiceLifetime.Singleton));
    using var sp2 = s2.BuildServiceProvider();
    var resolved = sp2.GetRequiredService(cacheType);
    if (resolved is null) throw new InvalidOperationException("null");
});

// ---------------------------------------------------------------------------------------------
// F. Closed-generic INTERNAL type (AsyncEnumerable<T>) — the hardest shape in the inventory.
// ---------------------------------------------------------------------------------------------
Check("AsyncEnumerable<string>: construct via reflection", "reflection, net8+", () =>
{
    var open = typeof(GrainReferenceActivator).Assembly.GetType("Orleans.Runtime.Utilities.AsyncEnumerable`1", throwOnError: true)!;
    var closed = open.MakeGenericType(typeof(string));
    var published = new List<string>();
    var instance = Activator.CreateInstance(closed,
        "initial", (Func<string, string, bool>)((_, _) => true), (Action<string>)published.Add)!;
    var publish = closed.GetMethod("Publish", [typeof(string)])!;
    publish.Invoke(instance, ["second"]);
    if (published.Count != 2) throw new InvalidOperationException($"published {published.Count} values");
});

#if NET10_0_OR_GREATER
// Documented limitation: an [UnsafeAccessorType] accessor for a CLOSED generic internal type
// cannot match members whose signatures use the type parameter (ELEMENT_TYPE_VAR) — generic
// parameters must match the target "in form and index" (dotnet/runtime design docs), and a
// closed accessor signature ('string') does not match the target's '!0'. Verified here: the
// runtime throws MissingMethodException. Closed-generic internal types need reflection instead.
Check("AsyncEnumerable<string> via accessor throws (known limit)", "UnsafeAccessorType, net10", () =>
{
    var published = new List<string>();
    try
    {
        Accessors.NewAsyncEnumerableOfString("initial", (_, _) => true, published.Add);
        throw new InvalidOperationException("unexpectedly succeeded — the runtime limitation has been lifted; update FORK-EXIT-SPIKE.md");
    }
    catch (MissingMethodException)
    {
        // expected
    }
});
#endif

// ---------------------------------------------------------------------------------------------
// G. GrainVersionManifest.GetLocalVersion — the one ☑-not-✅ row in FORK-EXIT-SPIKE.md §3/P3.
//    Finding: the type lives in Orleans.Core (namespace Orleans.Runtime.Versions), NOT the
//    Orleans.Runtime assembly as the sanity-check note assumed. Probed here end-to-end anyway:
//    construct with a manifest provider whose local manifest declares version 3 for "iprobe",
//    then read it back through the internal member.
// ---------------------------------------------------------------------------------------------
Check("GrainVersionManifest ctor + GetLocalVersion via reflection", "reflection, net8+", () =>
{
    var vmType = typeof(GrainReferenceActivator).Assembly.GetType("Orleans.Runtime.Versions.GrainVersionManifest", throwOnError: true)!;
    var manifest = Activator.CreateInstance(vmType, new ProbeClusterManifestProvider())!;
    var version = (ushort)vmType.GetMethod("GetLocalVersion")!.Invoke(manifest, [GrainInterfaceType.Create("iprobe")])!;
    if (version != 3) throw new InvalidOperationException($"expected version 3, got {version}");
});

#if NET10_0_OR_GREATER
Check("GrainVersionManifest ctor + GetLocalVersion via accessor", "UnsafeAccessorType, net10", () =>
{
    var manifest = Accessors.NewGrainVersionManifest(new ProbeClusterManifestProvider());
    var version = Accessors.GetLocalVersion(manifest, GrainInterfaceType.Create("iprobe"));
    if (version != 3) throw new InvalidOperationException($"expected version 3, got {version}");
});

// ---------------------------------------------------------------------------------------------
// H. Accessor pointed at the Orleans.Runtime ASSEMBLY (WP-R step 1 / sanity-check note 1).
//    GrainVersionManifest turned out to live in Orleans.Core, so this check exists purely to
//    prove that [UnsafeAccessorType] resolves internal types inside Orleans.Runtime.dll when
//    the probe references the package: construct the internal SiloManifestProvider (all-public
//    ctor parameters) and read its public-on-internal SiloManifest property.
// ---------------------------------------------------------------------------------------------
Check("SiloManifestProvider (Orleans.Runtime asm): ctor + SiloManifest via accessor", "UnsafeAccessorType, net10", () =>
{
    var provider = Accessors.NewSiloManifestProvider(
        [], [],
        Options.Create(new Orleans.Configuration.GrainTypeOptions()),
        new GrainTypeResolver([], sp.GetRequiredService<Orleans.Serialization.TypeSystem.TypeConverter>()),
        sp.GetRequiredService<GrainInterfaceTypeResolver>(),
        sp.GetRequiredService<Orleans.Serialization.TypeSystem.TypeConverter>());
    var manifest = Accessors.GetSiloManifest(provider);
    if (manifest is null || !manifest.Interfaces.IsEmpty) throw new InvalidOperationException("unexpected manifest contents");
});
#endif

Console.WriteLine();
Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures;

// ============================================================================================
// Support types
// ============================================================================================

file static class Accessors
{
    // A: internal property on a public type — plain UnsafeAccessor, available since net8.0.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Runtime")]
    public static extern IGrainReferenceRuntime GetGrainReferenceRuntime(GrainReference reference);

#if NET10_0_OR_GREATER
    // B: statics on the internal static class Orleans.Runtime.RuntimeContext.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SetExecutionContext")]
    public static extern void SetExecutionContext(
        [UnsafeAccessorType("Orleans.Runtime.RuntimeContext, Orleans.Core.Abstractions")] object? ignored,
        IGrainContext newContext, out IGrainContext? currentContext);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ResetExecutionContext")]
    public static extern void ResetExecutionContext(
        [UnsafeAccessorType("Orleans.Runtime.RuntimeContext, Orleans.Core.Abstractions")] object? ignored,
        IGrainContext? originalContext);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_Current")]
    public static extern IGrainContext? GetCurrentContext(
        [UnsafeAccessorType("Orleans.Runtime.RuntimeContext, Orleans.Core.Abstractions")] object? ignored);

    // C: construct an internal type and call its (public-on-internal) members.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("Orleans.GrainReferences.RpcProvider, Orleans.Core")]
    public static extern object NewRpcProvider(
        IOptions<TypeManifestOptions> config, GrainInterfaceTypeResolver resolver, Orleans.Serialization.TypeSystem.TypeConverter typeConverter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryGet")]
    public static extern bool RpcProviderTryGet(
        [UnsafeAccessorType("Orleans.GrainReferences.RpcProvider, Orleans.Core")] object provider,
        GrainInterfaceType interfaceType, out Type? result);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("Orleans.InterfaceToImplementationMappingCache, Orleans.Core")]
    public static extern object NewMappingCache();

    // C+D composed: internal ctor taking an internal-interface-typed parameter.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("Orleans.GrainFactory, Orleans.Core")]
    public static extern object NewGrainFactory(
        [UnsafeAccessorType("Orleans.Runtime.IRuntimeClient, Orleans.Core")] object runtimeClient,
        GrainReferenceActivator referenceActivator,
        GrainInterfaceTypeResolver interfaceTypeResolver,
        Orleans.GrainInterfaceTypeToGrainTypeResolver interfaceToTypeResolver);

    // F: closed instantiation of an internal generic type via the string type-name syntax.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("Orleans.Runtime.Utilities.AsyncEnumerable`1[[System.String, System.Private.CoreLib]], Orleans.Core")]
    public static extern object NewAsyncEnumerableOfString(
        string initialValue, Func<string, string, bool> updateValidator, Action<string> onPublished);

    // G: GrainVersionManifest — internal in Orleans.Core, namespace Orleans.Runtime.Versions.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("Orleans.Runtime.Versions.GrainVersionManifest, Orleans.Core")]
    public static extern object NewGrainVersionManifest(IClusterManifestProvider clusterManifestProvider);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetLocalVersion")]
    public static extern ushort GetLocalVersion(
        [UnsafeAccessorType("Orleans.Runtime.Versions.GrainVersionManifest, Orleans.Core")] object manifest,
        GrainInterfaceType interfaceType);

    // H: internal type physically inside Orleans.Runtime.dll (ALC/TPA resolution probe).
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    [return: UnsafeAccessorType("Orleans.Metadata.SiloManifestProvider, Orleans.Runtime")]
    public static extern object NewSiloManifestProvider(
        IEnumerable<IGrainPropertiesProvider> grainPropertiesProviders,
        IEnumerable<IGrainInterfacePropertiesProvider> grainInterfacePropertiesProviders,
        IOptions<Orleans.Configuration.GrainTypeOptions> grainTypeOptions,
        GrainTypeResolver typeProvider,
        GrainInterfaceTypeResolver interfaceIdProvider,
        Orleans.Serialization.TypeSystem.TypeConverter typeConverter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_SiloManifest")]
    public static extern GrainManifest GetSiloManifest(
        [UnsafeAccessorType("Orleans.Metadata.SiloManifestProvider, Orleans.Runtime")] object provider);
#endif
}

// IClusterManifestProvider is public; a hand-rolled implementation whose local manifest declares
// interface "iprobe" at version 3 (via the public WellKnownGrainInterfaceProperties.Version key).
file sealed class ProbeClusterManifestProvider : IClusterManifestProvider
{
    private static readonly GrainManifest Local = new(
        System.Collections.Immutable.ImmutableDictionary<GrainType, GrainProperties>.Empty,
        System.Collections.Immutable.ImmutableDictionary<GrainInterfaceType, GrainInterfaceProperties>.Empty.Add(
            GrainInterfaceType.Create("iprobe"),
            new GrainInterfaceProperties(
                System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add(
                    WellKnownGrainInterfaceProperties.Version, "3"))));

    public ClusterManifest Current { get; } = new(
        MajorMinorVersion.MinValue,
        System.Collections.Immutable.ImmutableDictionary<SiloAddress, GrainManifest>.Empty);

    public GrainManifest LocalGrainManifest => Local;

    public IAsyncEnumerable<ClusterManifest> Updates => GetUpdates();

    private async IAsyncEnumerable<ClusterManifest> GetUpdates()
    {
        yield return Current;
        await Task.CompletedTask;
    }
}

// GrainReference has a protected ctor — subclassing the PUBLIC base is fine without IVT.
file sealed class ProbeGrainReference : GrainReference
{
    private ProbeGrainReference(GrainReferenceShared shared, IdSpan key) : base(shared, key) { }
    public static ProbeGrainReference Create(GrainReferenceShared shared, IdSpan key) => new(shared, key);
}

file sealed class DummyGrainReferenceRuntime : IGrainReferenceRuntime
{
    public ValueTask<T> InvokeMethodAsync<T>(GrainReference reference, Orleans.Serialization.Invocation.IInvokable request, InvokeMethodOptions options) => throw new NotSupportedException();
    public ValueTask InvokeMethodAsync(GrainReference reference, Orleans.Serialization.Invocation.IInvokable request, InvokeMethodOptions options) => throw new NotSupportedException();
    public void InvokeMethod(GrainReference reference, Orleans.Serialization.Invocation.IInvokable request, InvokeMethodOptions options) => throw new NotSupportedException();
    public object Cast(IAddressable grain, Type interfaceType) => throw new NotSupportedException();
}

file sealed class DummyGrainContext : IGrainContext
{
    public GrainReference GrainReference => throw new NotSupportedException();
    public GrainId GrainId => GrainId.Create("probe", "ctx");
    public object? GrainInstance => null;
    public ActivationId ActivationId => throw new NotSupportedException();
    public GrainAddress Address => throw new NotSupportedException();
    public IServiceProvider ActivationServices => throw new NotSupportedException();
    public IGrainLifecycle ObservableLifecycle => throw new NotSupportedException();
    public IWorkItemScheduler Scheduler => throw new NotSupportedException();
    public Task Deactivated => Task.CompletedTask;
    public bool Equals(IGrainContext? other) => ReferenceEquals(this, other);
    public void SetComponent<TComponent>(TComponent? value) where TComponent : class { }
    public TComponent? GetComponent<TComponent>() where TComponent : class => null;
    public TTarget? GetTarget<TTarget>() where TTarget : class => null;
    // Orleans 10.x additions to ITargetHolder; harmless extras when compiling against 9.1.2.
    public object? GetTarget() => null;
    public object? GetComponent(Type componentType) => null;
    public void Activate(Dictionary<string, object>? requestContext, CancellationToken cancellationToken) { }
    public void ReceiveMessage(object message) { }
    public void Deactivate(Orleans.DeactivationReason deactivationReason, CancellationToken cancellationToken) { }
    public void Rehydrate(IRehydrationContext context) { }
    public void Migrate(Dictionary<string, object>? requestContext, CancellationToken cancellationToken) { }
}

// DispatchProxy implementation backing the internal IRuntimeClient interface.
// Must be public and non-sealed for DispatchProxy.Create.
public class RuntimeClientProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "GetResponseTimeout") return TimeSpan.FromSeconds(30);
        var returnType = targetMethod?.ReturnType;
        if (returnType == typeof(void) || returnType is null) return null;
        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}
