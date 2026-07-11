# Design — exit-orleans-fork

## Context

`granville/docs/FORK-EXIT-SPIKE.md` (WP-G, GO verdict) is the grounding document; this change
implements its §5 steps 1–2 (de-internalize + accessor shim) and the package flip for
`src/Rpc` + `test/Rpc`. Step 3's machinery deletion and sample repointing are WP-K.
Ground truth for accessibility below was re-verified by reflection against stock
`Microsoft.Orleans.{Core,Core.Abstractions,Runtime,Serialization}` 9.1.2 (2026-07-11), and the
one previously-unprobed accessor row (`GrainVersionManifest.GetLocalVersion`, plus accessor
resolution into `Orleans.Runtime.dll`) is now probe-verified green (see FORK-EXIT-SPIKE.md
Appendix A additions).

## Goals / Non-Goals

- Goals: `src/Rpc` + `test/Rpc` build and pass against stock `Microsoft.Orleans.* 9.1.2`;
  net10.0 only; internal access confined to one `OrleansInternals` class with a loud startup
  self-check; fork pipeline still usable via `UseGranvilleOrleans=true` until WP-K.
- Non-Goals: WP-K machinery deletion / sample repointing; WP-P streaming rework (the legacy
  `IAsyncEnumerable` path is kept behavior-identical, minus internal types); D7 keyed-only DI
  cleanup (ROADMAP 2.4); Orleans 10.x bump (WP-H).

## Decisions

### D-1. Grain factory: own `RpcGrainFactory : IGrainFactory` shared by client and server

Orleans' `GrainFactory` is internal and its ctor needs internal `IRuntimeClient`; reusing it
compositionally is pointless (spike §3 P1). One public-API implementation (in
`Orleans.Rpc.Client`? No — both halves need it without cross-referencing: the implementation is
duplicated per assembly today via two `RpcGrainFactory` classes; we keep two thin classes, both
over the same public primitives):

- `GetGrain<T>(key…)`: resolve `GrainInterfaceType` via public `GrainInterfaceTypeResolver`,
  map to `GrainType` via keyed (`"rpc"`) public `GrainInterfaceTypeToGrainTypeResolver`, build
  `GrainId`, create the reference via public `GrainReferenceActivator.CreateReference`, cast.
- `CreateObjectReference` / `DeleteObjectReference`: `NotSupportedException` (unchanged —
  observers arrive with WP-Q).
- Key-extension grains use public `GrainIdKeyExtensions` + `GrainId.Create`.
- `grainClassNamePrefix` parameters: supported exactly as Orleans does — the public
  `GrainInterfaceTypeToGrainTypeResolver.GetGrainType(interfaceType, prefix)` overload exists,
  so no behavior change was needed.

`RpcClusterClient` implements `IClusterClient` (public) + `IRpcClient` + `IHostedService` and
delegates `IGrainFactory` members to the RPC factory. `IInternalClusterClient`,
`GetSystemTarget`, `Cast(IAddressable)` and `CreateObjectReference(IAddressable)` members are
deleted (verified unused in `src/Rpc`, `test/Rpc`, `granville/samples`).

`OutsideRpcClient.InternalGrainFactory` (`IInternalGrainFactory`) becomes
`GrainFactory` (`IGrainFactory`), resolved keyed `"rpc"` as today.

### D-2. `IRuntimeClient` implementations deleted, no replacement

The proxies' call path is `proxy → GrainReference(Shared.Runtime) → IGrainReferenceRuntime`
(public), which RPC already implements (`RpcGrainReferenceRuntime` client-side; server-side
references go through Orleans' path only in the fork — see D-4). `IRuntimeClient` existed to
feed Orleans' internal `GrainFactory` ctor and Orleans' internal `GrainReferenceRuntime`; both
uses disappear. The client's `Runtime.RpcRuntimeClient` wrapper and `OutsideRpcRuntimeClient`,
and the server's `RpcRuntimeClient`, are deleted outright — nothing else consumes them
(verified by grep; the server registration `IRuntimeClient → RpcRuntimeClient` existed for
Orleans' `GrainReferenceRuntime`, which is also deleted).

### D-3. Proxy-type lookup: own `RpcProxyProvider` from `TypeManifestOptions.InterfaceProxies`

Replaces both `OrleansRpcProviderAdapter : Orleans.GrainReferences.RpcProvider` (internal base)
and the delegation. Implementation mirrors Orleans' `RpcProvider` (~40 LOC): walk public
`IOptions<TypeManifestOptions>.Value.InterfaceProxies`, for each proxy class find the grain
interface it implements (via `GrainInterfaceTypeResolver.GetGrainInterfaceType`), index
`GrainInterfaceType → proxy Type`, handle constructed generics the way Orleans does (open
generic definition lookup + `MakeGenericType`). The assembly-scanning `GranvilleRpcProvider`
(GranvilleCodeGen namespace scan) is kept as-is for fork-pipeline consumers until WP-K.

### D-4. Server-side references: RPC activator provider on the server too

The fork's server DI used Orleans' internal `GrainReferenceRuntime` +
`GrainReferenceActivatorProvider` + `UntypedGrainReferenceActivatorProvider` for
`RpcGrainFactory`-created references (grain-to-grain calls inside an RPC server). All three are
internal. Replacement: a server-side `IGrainReferenceRuntime` implementation
(`RpcServerGrainReferenceRuntime`) that dispatches through the server's local `RpcCatalog`
activation path (same-process invoke, mirroring what the deleted Orleans plumbing did via
`RpcRuntimeClient.SendRequest` — which threw `NotImplementedException`, i.e. server-side
grain-to-grain references never worked in the fork either). To stay behavior-faithful and
low-risk, the server registers the RPC activator provider creating plain `GrainReference`s
bound to that runtime; the runtime throws the same "use RPC transport directly"
`NotSupportedException` the fork produced when actually invoked. (Making server-side
grain-to-grain calls work is future scope; this change must not silently promise it.)

### D-5. `GrainReference.Runtime` check and Orleans fallback removed

`IGrainReferenceRuntime` implementations are only ever invoked via `GrainReferenceShared`
instances RPC constructed (proxy dispatch goes through `Shared.Runtime`), so the
`reference.Runtime != this` internal-property check is dead-by-construction on the invoke path:
the RPC path is taken unconditionally. The fallback delegation to Orleans' internal
`GrainReferenceRuntime` (client `Cast` of non-RPC interfaces, misrouted invokes) is deleted;
`Cast` of a non-RPC interface through the RPC runtime throws `NotSupportedException` naming the
interface and pointing at the Orleans client. This removes the last `GrainReference.Runtime`
access (spike P3 row "better: eliminate").

### D-6. Manifest building: own `RpcManifestProvider`, no `SiloManifestProvider` base

Reimplements the ~90 LOC of `SiloManifestProvider` on public types: iterate
`IOptions<GrainTypeOptions>.Value.Classes/Interfaces`, populate properties via the public
`IGrainPropertiesProvider` / `IGrainInterfacePropertiesProvider` sets, build `GrainManifest`
(public) and `GrainClassMap` (public type, public ctor — verified). Three internal property
providers the fork registered are reimplemented on their public attribute-facing interfaces
(`IGrainPropertiesProviderAttribute`, `IGrainInterfacePropertiesProviderAttribute` — public):

- `TypeNameGrainPropertiesProvider` → own `RpcTypeNameGrainPropertiesProvider` (type-name /
  full-type-name keys, per `WellKnownGrainTypeProperties`).
- `ImplementedInterfaceProvider` → own `RpcImplementedInterfaceProvider`
  (`interface.N` keys — load-bearing for interface→grain mapping).
- `AttributeGrainInterfacePropertiesProvider` → own attribute-walking provider (this is what
  stamps `[Version]` into the manifest; the fork's client had it commented out — adding it is a
  strict improvement and keeps versions correct server-side).

### D-7. Version lookup: own `RpcInterfaceVersionProvider` instead of `GrainVersionManifest`

`GetLocalVersion` is probe-verified accessor-reachable, but shimming would also require keeping
an internal type registered in DI (P2), so it is reimplemented (~30 LOC): read the keyed
`IClusterManifestProvider("rpc")`'s local manifest `Interfaces[id].Properties[Version]`, with
the same constructed-generic fallback semantics, cached per interface.

### D-8. DI registration disposition table (P2 audit)

Client (`DefaultRpcClientServices`):

| Registration | Stock accessibility | Consumed by RPC? | Disposition |
|---|---|---|---|
| `DefaultOptionsFormatter<>` / `DefaultOptionsFormatterResolver<>` | internal | no (no options logger in RPC) | delete (keep public `ConfigureFormatter<>` calls only if public — else delete those too) |
| `EnvironmentStatisticsProvider`, `OldEnvironmentStatistics` + `IApp/IHostEnvironmentStatistics` | internal | no | delete |
| `IInternalClusterClient` mapping | internal | no | delete |
| `ClientGrainContext` + `IGrainContextAccessor` | internal | no | delete |
| `OutsideRpcRuntimeClient` / `IRuntimeClient` | (own class impl. internal iface) | see D-2 | delete |
| Orleans `GrainFactory` (unkeyed + keyed) + `IInternalGrainFactory` | internal | via `InternalGrainFactory` | replace with own `RpcGrainFactory` (D-1) |
| `InterfaceToImplementationMappingCache` | internal | no (client) | delete |
| Orleans `GrainReferenceRuntime` | internal | fallback (D-5) | delete |
| `GrainReferenceActivatorProvider`, `UntypedGrainReferenceActivatorProvider` | internal | fallback activation | delete (RPC provider only) |
| `OrleansRpcProviderAdapter : RpcProvider` | internal base | proxy lookup | replace (D-3) |
| `IGrainCancellationTokenRuntime`/`GrainCancellationTokenRuntime` (×2 dupes) | internal | no | delete |
| `ClientProviderRuntime` / `IProviderRuntime` | internal | no | delete |
| `MessageFactory` | internal | no | delete |
| `TypeNameGrainPropertiesProvider` | internal | no (client builds no manifest) | delete |
| `GrainVersionManifest` | internal | reference activation | replace (D-7) |
| `DefaultGrainTypeOptionsProvider` | internal | **yes** — `GrainTypeOptions.Interfaces` feeds handshake contract validation (`OutsideRpcClient.GetLocalGrainInterfacesById`); caught by `AdversarialDispatchTests.Server_Published_Contract_Hash_Keys_Align_With_Client_Local_Keys` | replace with own `RpcClientGrainTypeOptionsProvider` |
| `MigrationContext.SerializationHooks` | internal | no | delete |
| `GrainTypeResolver`, `AttributeGrainTypeProvider`, `GrainBindingsResolver`, options formatters (`ConfigureFormatter<>` calls), `Configure<TypeManagementOptions>` | public | no client-side consumer | delete (dead registrations/config, D3 policy) |
| `OnDeserializedCallbacks`, `OrleansJsonSerializer` + configurator, `GrainInterfaceTypeResolver` + attribute provider, `GrainReferenceActivator`, keyed manifest/resolver, `GrainPropertiesResolver` | public | various | keep |

Server (`DefaultRpcServerServices`), beyond the shared rows above:

| Registration | Stock accessibility | Consumed by RPC? | Disposition |
|---|---|---|---|
| `TimerRegistry` (`ITimerRegistry`) | internal | `RpcGrainRuntime.TimerRegistry` (lazy) | delete; `RpcGrainRuntime.TimerRegistry` throws `NotSupportedException` (timers could not fire in RPC mode anyway — `IGrainContext.Scheduler` throws) |
| `AsyncTimerFactory` / `IAsyncTimerFactory` | internal | no | delete |
| `CancellationSourcesExtension` | internal | no | delete |
| `GrainCountStatistics` | internal | no | delete |
| `MessagingTrace` | internal | no | delete |
| `ClientObserverPlacementStrategyResolver` / `PlacementStrategyResolver` / `RandomPlacement` | internal / public / public | no | delete all three (registered for a code path RPC never executes) |
| `SiloManifestProvider` base of `RpcManifestProvider` | internal | manifest | replace (D-6) |
| `ImplementedInterfaceProvider` | internal | manifest | replace (D-6) |
| `ClientMessagingOptions` configure block | public | no reader | delete (dead config, D3 policy) |
| `GrainClassMap`, `GrainTypeResolver`, `ILocalSiloDetails` adapter, `IGrainRuntime → RpcGrainRuntime`, `AttributeGrainBindingsProvider` etc. | public | yes | keep |

### D-9. Streaming-path internals (P3, accessor-impossible)

- `MultiServerManifestProvider._updates`: own `single-writer async-enumerable` replacement —
  the fork configured Orleans' `AsyncEnumerable<T>` to *never accept updates*, so the faithful
  replacement yields the initial manifest and then waits until cancellation. Implemented as a
  private ~30-LOC iterator; no `System.Threading.Channels` needed for a never-updating stream.
- `RpcConnection` legacy `IAsyncEnumerable` dispatch: replace
  `InterfaceToImplementationMappingCache.GetOrCreate(...).ImplementationMethod` with an own
  `ConcurrentDictionary<(Type grainClass, Type iface), Dictionary<MethodInfo, MethodInfo>>`
  built via `Type.GetInterfaceMap` (~40 LOC), keeping dispatch behavior identical until WP-P
  reworks the path.

### D-10. `OrleansInternals` + startup self-check

`src/Rpc/Orleans.Rpc.Server/Runtime/OrleansInternals.cs` (server-only — the client needs no
internal access at all after D-1..D-9): static class exposing `SetExecutionContext`,
`ResetExecutionContext`, `Current` via `[UnsafeAccessor(StaticMethod)]` +
`[UnsafeAccessorType("Orleans.Runtime.RuntimeContext, Orleans.Core.Abstractions")]`.
`VerifyAccessible()` exercises each binding (set/read/reset with a throwaway context) inside
try/catch and throws `InvalidOperationException` naming the exact member and the Orleans
version on failure; called from the RPC server lifecycle's first stage so hosts fail at startup,
not first activation. Under `UseGranvilleOrleans=true` the accessor strings must name
`Granville.Orleans.Core.Abstractions` instead — handled with `#if GRANVILLE_ORLEANS` +
a `DefineConstants` addition tied to the property.

### D-11. Package flip mechanics

- `Directory.Packages.props`: add `Microsoft.Orleans.{Core,Core.Abstractions,Runtime,
  Serialization,Serialization.Abstractions,Sdk,CodeGenerator,Analyzers,Server,Client}`
  `PackageVersion` entries pinned **9.1.2**.
- Each `src/Rpc` / `test/Rpc` csproj: two conditional `ItemGroup`s —
  default → `Microsoft.Orleans.*`; `'$(UseGranvilleOrleans)' == 'true'` → `Granville.Orleans.*`
  (current IDs, unchanged). `build-granville-rpc-packages.ps1` passes
  `-p:UseGranvilleOrleans=true`; `Orleans.Rpc.*` csproj adds
  `GRANVILLE_ORLEANS` to `DefineConstants` under the same condition.
- TFM: `net8.0` → `net10.0` in all `src/Rpc` + `test/Rpc` projects. Root `global.json` bumped to
  SDK 10 (`rollForward: latestFeature`); the .NET 10 SDK builds the remaining net8.0 fork
  projects unchanged.
- Codegen: default build uses `Microsoft.Orleans.Sdk`/`CodeGenerator` 9.1.2 (generated metadata
  type names are identical — `OrleansCodeGen.<AssemblyNameSansDots>` — so the
  `Metadata_GranvilleRpcAbstractions` force-load keeps working); fork build keeps
  `Granville.Orleans.Sdk`.

## Risks / Trade-offs

- **Behavior-changing reimplementations are unprobed** (spike's own warning): mitigated by the
  full `test/Rpc` suite against stock packages plus the fork-pipeline compile check.
- **Coexistence fallback removal (D-5)** could surface in mixed Orleans+RPC hosts (Shooter):
  samples stay on pinned fork packages until WP-K, so exposure is deferred and WP-K's
  validation covers it; the keyed-only cleanup (ROADMAP 2.4) is the real fix.
- **SDK 10 for the whole repo**: `Orleans.sln` and fork scripts must still build; verified as
  part of this change's test pass.
- **Accessor bindings are runtime-late**: mitigated by the startup self-check + the
  fork-exit-spike probe as the per-release canary (ROADMAP 2.3).

## Migration Plan

Stages land as separate commits, fork-buildable at every point:
1. De-internalize client + server on the fork references (suite green on fork).
2. DI audit deletions/replacements (suite green on fork).
3. Streaming internals replacement (suite green on fork).
4. `OrleansInternals` + self-check.
5. Package flip (conditional refs, net10.0, SDK 10) — suite green on **stock**; fork pipeline
   compile-verified with `UseGranvilleOrleans=true`.

Rollback: revert the flip commit(s); stages 1–4 are safe to keep regardless.

## Open Questions

- None blocking. WP-K decides shim/redirect fate and Shooter TFM; WP-P deletes the legacy
  streaming path this change deliberately preserved.
