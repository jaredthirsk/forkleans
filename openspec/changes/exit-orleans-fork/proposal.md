# Change: Exit the Orleans fork — build Granville RPC against stock Microsoft.Orleans 9.1.2

## Why

The fork exists for exactly one reason: `InternalsVisibleTo` access to Orleans internals. The
WP-G spike (`granville/docs/FORK-EXIT-SPIKE.md`, GO verdict, sanity-checked) showed ~80% of that
internal surface exists only because `src/Rpc` copied Orleans' internal composition and can be
restructured onto public APIs, and the irreducible remainder (`RuntimeContext`) is reachable via
`[UnsafeAccessorType]` on net10.0. Exiting the fork drops per-Orleans-release sync cost from
~1–2 weeks (rebuild fork) to ~1–2 days (dependency bump) and turns the Phase 5 upstream pitch
from "grant us access" into "bless this ~1-API surface".

## What Changes

- **De-internalize the P1 surface** (implement/subclass sites — no accessor can cover these):
  - `RpcGrainFactory` (client + server) reimplemented as a public-API `IGrainFactory`
    implementation over `GrainReferenceActivator` + `GrainInterfaceTypeToGrainTypeResolver`
    (drops the internal `GrainFactory` base class and internal `IRuntimeClient` ctor dependency).
  - `RpcProxyProvider` rebuilt as an own lookup from `GrainInterfaceType` → generated proxy
    `Type`, computed from public `TypeManifestOptions.InterfaceProxies` (replaces the
    `OrleansRpcProviderAdapter : Orleans.GrainReferences.RpcProvider` subclass).
  - `RpcManifestProvider` rebuilt standalone on public `IGrainPropertiesProvider` /
    `IGrainInterfacePropertiesProvider` / `GrainTypeOptions` (replaces the
    `SiloManifestProvider` subclass).
  - **BREAKING (internal surface only):** the `IRuntimeClient` implementations
    (`OutsideRpcRuntimeClient`, client `Runtime.RpcRuntimeClient`, server `RpcRuntimeClient`)
    and the `IInternalClusterClient` / `IInternalGrainFactory` implementations are deleted.
    `RpcClusterClient` implements public `IClusterClient` only; `GetSystemTarget` /
    `Cast(IAddressable)` internal-factory delegation is removed (nothing in `test/Rpc` or the
    samples uses them).
- **Audit of the ~20 copied internal DI registrations** (P2): each deleted or replaced on public
  APIs — see `design.md` for the per-registration disposition table. No internal type is
  registered via reflection.
- **Accessor-impossible internals eliminated** (P3):
  - `InterfaceToImplementationMappingCache` (internal, nested-struct API) replaced by an own
    interface→implementation `MethodInfo` map for the legacy `IAsyncEnumerable` dispatch path
    (behavior-preserving; the path itself is reworked by WP-P, which is not yet landed).
  - Internal `Orleans.Runtime.Utilities.AsyncEnumerable<T>` in `MultiServerManifestProvider`
    replaced by an own minimal implementation of the manifest-updates stream.
  - The `GrainReference.Runtime` internal-property identity check and the fallback delegation to
    Orleans' internal `GrainReferenceRuntime` are removed: RPC's `IGrainReferenceRuntime` is only
    ever invoked through `GrainReferenceShared` instances RPC itself created, so the RPC path is
    taken unconditionally; `Cast` binds through the RPC-owned activator (server-side, a
    proxy-less interface fails with an actionable error naming the interface).
- **`OrleansInternals` accessor shim**: one static class using `[UnsafeAccessor]` /
  `[UnsafeAccessorType]` for the irreducible remainder — `RuntimeContext.SetExecutionContext` /
  `ResetExecutionContext` / `Current` — plus a startup self-check that fails loudly (exception
  naming the missing member) if a future Orleans release breaks a binding.
- **Package flip**: `src/Rpc/*` and `test/Rpc/*` reference stock `Microsoft.Orleans.*` **9.1.2**
  from nuget.org by default; **net10.0 only** (decision 2026-07-11: no net8.0 multi-target, no
  reflection fallbacks). The fork pipeline keeps working until WP-K via an opt-in
  `UseGranvilleOrleans=true` build property that swaps the package IDs back to
  `Granville.Orleans.*` (used by `build-granville-rpc-packages.ps1`).
- **Out of scope** (ROADMAP 3.3 / WP-K): deleting fork build machinery, shims,
  assembly-redirect tooling; repointing the Shooter sample (stays pinned to published
  `9.1.2.204` fork packages; its net9.0 TFM must be bumped when WP-K repoints it).

## Impact

- Affected specs: new capability `orleans-integration` (ADDED requirements). Existing
  `rpc-method-dispatch` / `rpc-client-resilience` / `rpc-contract-validation` behavior is
  unchanged.
- Affected code: `src/Rpc/Orleans.Rpc.Client/*`, `src/Rpc/Orleans.Rpc.Server/*`,
  `src/Rpc/Orleans.Rpc.Abstractions|Sdk|Security|Transport.*` (csproj only),
  `test/Rpc/*` (csproj + any internal-API usage), `Directory.Packages.props`, `global.json`
  (SDK 10 for net10.0 targets), `granville/scripts/build-granville-rpc-packages.ps1`
  (passes `UseGranvilleOrleans=true`), `granville/test/fork-exit-spike/` (probe extended —
  already landed), `granville/docs/FORK-EXIT-SPIKE.md`.
- Behavior deltas (all previously-broken or unused paths, now explicit):
  - Grain timers in RPC mode: previously registered Orleans' internal `TimerRegistry` whose
    timers could not fire correctly (RPC's `IGrainContext.Scheduler` throws); now
    `IGrainRuntime.TimerRegistry` throws `NotSupportedException` with a clear message.
  - **BREAKING:** `GrainCancellationToken` can no longer be serialized over RPC. Orleans' own
    codec is activated lazily and requires the internal `IGrainCancellationTokenRuntime` the
    RPC hosts no longer register, so both hosts register an explicit
    `GrainCancellationTokenNotSupportedCodec` that throws `NotSupportedException` with
    guidance to use plain `CancellationToken` (per WP-P / ROADMAP P.1). In the fork the token *did*
    serialize (the registrations existed), but its cancellation never propagated over RPC —
    propagation runs over Orleans' `ICancellationSourcesExtension` grain-extension messaging,
    which RPC transports lack and whose server-side extension the fork never registered — so
    fork-era "support" was a silent trap, not a working feature. *(Validation-1 F2 fix;
    decision recorded for WP-P's cancellation design.)*
  - Grain-reference binding is now explicit and name-agnostic *(validation-1 F1 fix)*: each
    RPC host owns a keyed (`"rpc"`) `GrainReferenceActivator` containing exactly the RPC
    activator provider, which binds every grain/interface pair (proxy-backed when a generated
    proxy exists). The fork-era `"Rpc"`-in-the-name heuristic is gone; in Orleans-coexistence
    hosts the keyed-DI boundary — never type names — decides which system binds a reference,
    and no RPC provider or reference runtime is registered as an unkeyed service that could
    capture references inside an Orleans host's activator. Requesting a typed server-side
    reference whose interface has no generated proxy fails with an actionable error naming
    the interface and pointing at code generation.
