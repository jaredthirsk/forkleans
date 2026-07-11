# Fork-exit spike: `[UnsafeAccessor]` against stock `Microsoft.Orleans.*`

**ROADMAP 2.1 / CRITICAL-REVIEW D10 — research spike, 2026-07-11.**
Question: can Granville RPC's remaining Orleans-internal access (post-WP-A / D1 surface) be
satisfied with `[UnsafeAccessor]` / `[UnsafeAccessorType]` against **stock `Microsoft.Orleans.*`
NuGet packages**, eliminating the fork?

**Answer: GO — but not via accessors alone.** Roughly 80% of the internal surface exists only
because `src/Rpc` *copied Orleans' internal composition* (implementing internal interfaces,
subclassing internal classes, re-registering Orleans' internal DI defaults); no accessor mechanism
can ever cover those, and they must be restructured onto public APIs — which is possible for every
one of them. The irreducible remainder (~5 APIs, dominated by `RuntimeContext`) is fully reachable
via `[UnsafeAccessorType]` on net10.0 and via cached reflection on net8.0, verified end-to-end by
the prototype against stock Orleans **9.1.2 and 10.2.1**.

Prototype: [`granville/test/fork-exit-spike/`](../test/fork-exit-spike/) — a probe that references
the official packages and exercises one representative of each access pattern.
All checks pass on net8.0 and net10.0 against 9.1.2, and on net10.0 against 10.2.1.

---

## 1. Method

1. **Ground-truth inventory.** Compiled the real `src/Rpc` sources (Abstractions, Security, Client,
   Server) against stock `Microsoft.Orleans.* 9.1.2` in an isolated harness. Caveat discovered on
   the way: when a compilation has *declaration-level* errors, `csc` never reaches method-body
   binding, so its error list silently omits body-level violations (~40% of the surface here).
   The inventory below therefore comes from a Roslyn `Compilation.GetDiagnostics()` pass, which
   binds everything: **104 errors (client) + 61 (server); Abstractions, Sdk, Security and both
   transports compile clean against stock packages already.**
2. **Accessibility diff 9.1.2 → 10.2.1.** Every internal type in the inventory is *still internal
   and identically shaped* in 10.2.1 (verified by reflection over both packages), so these findings
   transfer directly to the ROADMAP 2.2 bump. Only trivial drift observed: `ITargetHolder` gained
   two members; `MessagingTrace` gained an internal ctor dependency.
3. **Runtime feature research** (July 2026 status):
   - `UnsafeAccessorAttribute` (.NET 8+): zero-overhead access to private/internal **members**,
     cross-assembly, no IVT. Generics supported since .NET 9 (accessor's generic params must match
     the target's *in form and index*, constraints repeated exactly).
   - `UnsafeAccessorTypeAttribute` (**.NET 10 GA, stable**): string-named internal *types* in
     accessor signatures (declared as `object` placeholders). Reference types only; no field
     accessors yet (dotnet/runtime#119664); resolves via the requesting assembly's ALC/TPA
     (dotnet/runtime#126933). Not available on net8/net9 runtimes; the supported multi-TFM pattern
     is `net8.0;net10.0` with `#if NET10_0_OR_GREATER`.
   - **Hard limits (all mechanisms):** cannot implement an internal interface, cannot subclass an
     internal class, cannot override internal virtuals. The only true workarounds are
     `IgnoresAccessChecksTo` IL tricks (unsupported toolchain) or `DispatchProxy` (interfaces only,
     per-call reflection cost, not NativeAOT-friendly).
   - Orleans on NuGet: latest stable **10.2.1** (2026-06-24), TFMs **net8.0 + net10.0** — a
     fork-exited Granville.Rpc can multi-target the same pair.
4. **Prototype.** One representative probe per access pattern (§3 table, "Probe" column).

## 2. What the internal surface actually is

The Roslyn pass reduces to ~30 distinct internal APIs in four patterns:

| Pattern | Share | Accessor-coverable? |
|---|---|---|
| P1: RPC classes **implement internal interfaces / subclass internal classes** | 6 types | **Never** (type-system, not member access) |
| P2: **DI registration** of Orleans' internal defaults (copied `DefaultClientServices`/`DefaultSiloServices` blocks) | ~20 types | Not needed — reflection `Type` + `ServiceDescriptor` works on net8, but most registrations should be deleted or replaced instead |
| P3: **Member calls** on internal types / internal members of public types | ~7 members | Yes (net10 accessors; net8 reflection) |
| P4: Public APIs mistaken for internal in D10's estimate | — | No action needed |

P4 is good news worth naming: `GrainReferenceShared`, `GrainReferenceActivator`,
`IGrainReferenceRuntime`, `IGrainReferenceActivatorProvider`, `CodecProvider`,
`SerializerSessionPool`, `GrainInterfaceTypeToGrainTypeResolver`, `GrainPropertiesResolver`,
`GrainInterfaceTypeResolver`, and `Orleans.Configuration.Internal.ServiceCollectionExtensions`
(`AddFromExisting` — public despite the namespace) are all **public** in stock Orleans. The
serialization layer (`RpcSerializationSessionFactory`) and both transports need *nothing* internal.

## 3. API-by-API disposition

Verdicts: ✅ probe-verified · ☑ same mechanism as a probe-verified row · 🔨 restructure (replace, don't access).

### P1 — implement/subclass sites (must be restructured; no accessor can help)

| API (all internal) | Where used | Disposition |
|---|---|---|
| `IRuntimeClient` | `RpcRuntimeClient` (client+server), `OutsideRpcRuntimeClient` implement it | 🔨 Delete the implementations. RPC's proxies run on the **public** `IGrainReferenceRuntime`; the only thing forcing `IRuntimeClient` into RPC is constructing Orleans' `GrainFactory` (next row). Bridge option if ever needed: `DispatchProxy.Create(Type, Type)` produces an instance of the internal interface (✅ probe-verified, net8+). |
| `GrainFactory` | `RpcGrainFactory : GrainFactory` (client+server) | 🔨 Reimplement `RpcGrainFactory : IGrainFactory` (public) over public `GrainReferenceActivator` + `GrainInterfaceTypeToGrainTypeResolver`. Reusing Orleans' class compositionally is possible (✅ ctor accessor probe-verified, incl. passing a proxy through the internal-interface-typed ctor param) but pointless: `GrainFactory.GrainReferenceRuntime` hard-casts to the internal concrete `GrainReferenceRuntime`, which RPC standalone mode can't satisfy honestly. |
| `IInternalGrainFactory`, `IInternalClusterClient` | `RpcClusterClient` implements; `GetSystemTarget<T>` delegation | 🔨 Drop. RPC has no system targets; `IClusterClient` (public) is the real contract. Orleans-coexistence callers that want `IInternalClusterClient` get it from the real Orleans client. |
| `GrainReferences.RpcProvider` | `OrleansRpcProviderAdapter : RpcProvider`; `GranvilleRpcProvider` wraps it | 🔨 Reimplement: the class is a small lookup from `GrainInterfaceType` → generated proxy `Type` built from **public** `TypeManifestOptions.InterfaceProxies`. (Compositional reuse also ✅ probe-verified: ctor + `TryGet` via accessor and via reflection.) |
| `Metadata.SiloManifestProvider` | `RpcManifestProvider : SiloManifestProvider` (server) | 🔨 Reimplement: builds `ClusterManifest`/`GrainManifest` (public types) from public `IGrainPropertiesProvider`/`IGrainInterfacePropertiesProvider` sets. |

### P2 — DI registrations of internal types (copied Orleans service defaults)

`ClientGrainContext`¹, `ClientProviderRuntime`, `MessageFactory`, `MessagingTrace`,
`GrainVersionManifest`, `IGrainCancellationTokenRuntime`/`GrainCancellationTokenRuntime`,
`GrainReferenceActivatorProvider`, `UntypedGrainReferenceActivatorProvider`,
`TypeNameGrainPropertiesProvider`, `ImplementedInterfaceProvider`,
`DefaultGrainTypeOptionsProvider`, `DefaultOptionsFormatter<>`/`DefaultOptionsFormatterResolver<>`,
`EnvironmentStatisticsProvider`, `OldEnvironmentStatistics`, `GrainCountStatistics`,
`TimerRegistry`, `AsyncTimerFactory`/`IAsyncTimerFactory`, `CancellationSourcesExtension`,
`ClientObserverPlacementStrategyResolver`, `MigrationContext.SerializationHooks`,
`GrainReferenceRuntime`².

Mechanically these are all coverable on net8 with `Type.GetType(...)` + `ServiceDescriptor`
(✅ probe-verified). **But that's the wrong fix for most of them.** These blocks were copied
wholesale from Orleans' `DefaultClientServices`/`DefaultSiloServices`; a large share
(statistics, timers, cancellation-sources extension, migration hooks, message factory,
placement resolver) exist to serve Orleans-runtime code paths that RPC never executes.
Disposition: **audit and delete unused registrations; replace the genuinely-used ones with the
P1 reimplementations** (activator providers, grain-type options, properties providers all have
public interfaces). Reflection-DI stays a last-resort tool — with the caveat that internal ctor
graphs drift between releases (e.g. `MessagingTrace` gained a `MessagingInstruments` dependency
in 10.x), so every reflection registration is a per-release liability.

¹ `ClientGrainContext`'s ctor takes the internal `OutsideRuntimeClient` — chained internals; RPC
already has `SimpleRpcGrainContext`, so this registration should go, not be bridged.
² See P3 — needed only for Orleans-coexistence fallback.

### P3 — genuine internal-member access (the accessor/reflection remainder)

| API | Needed for | Reachable? | Mechanism | Caveats |
|---|---|---|---|---|
| `RuntimeContext.SetExecutionContext` / `ResetExecutionContext` / `Current` (internal static class) | `SimpleRpcGrainContext` sets the ambient context so the `Grain` base ctor and `RuntimeContext`-reading code work | ✅ yes | net10: `[UnsafeAccessorType]` static accessors; net8: cached reflection | Activation-time only (cold path) — reflection cost fine on net8. **The one truly irreducible internal.** |
| `GrainReference.Runtime` (internal property, public type) | identity check in `RpcGrainReferenceRuntime` | ✅ yes | plain `[UnsafeAccessor]`, net8+ | Better: replace the check with `reference is RpcGrainReference` and it disappears. |
| `GrainReferenceRuntime.InvokeMethodAsync<T>` / `InvokeMethod` (internal class) | fallback delegation for non-RPC grains in coexistence mode | ☑ avoidable | resolve Orleans' **public** `IGrainReferenceRuntime` from the Orleans client's registrations (keyed/marker-based) instead of the concrete class | Generic-method accessor on an internal type is the hairiest accessor shape; avoid rather than solve. |
| `GrainVersionManifest.GetLocalVersion(GrainInterfaceType)` | interface version stamped into `GrainReferenceShared` | ✅ yes (WP-R step 1) | reflection / net10 accessor; or reimplement (reads public `GrainManifest` properties) | Called once per interface type (cached in provider) — cold. Probe-verified 2026-07-11: ctor + `GetLocalVersion` via accessor against 9.1.2 and 10.2.1. Type lives in **Orleans.Core** (namespace `Orleans.Runtime.Versions`), not Orleans.Runtime.dll. |
| `InterfaceToImplementationMappingCache.GetOrCreate` + nested struct `Entry.ImplementationMethod` | server-side method mapping in `RpcConnection` | ⚠️ partially | `Entry` is an internal nested **struct** — `[UnsafeAccessorType]` is reference-type-only, so accessor coverage is impossible; reflection works | 🔨 Reimplement (~100 LOC) — or delete: post-D1 invokable dispatch shouldn't need it (remaining use is the legacy `IAsyncEnumerable` path being reworked in ROADMAP 1.8). |
| `Runtime.Utilities.AsyncEnumerable<T>` (internal generic class) | manifest-update stream in `MultiServerManifestProvider` | ⚠️ reflection only | closed-generic accessor **verified impossible** (probe: `MissingMethodException` — accessor's closed signature can't match the target's `!0` params); reflection works | 🔨 Reimplement (~150 LOC) or use `System.Threading.Channels`. |
| `Message` / `Message.Id` / `MessageFactory` | parameters of the `IRuntimeClient` methods RPC implements | ☑ moot | — | Vanishes with the P1 `IRuntimeClient` removal; RPC has its own wire protocol. |
| `IInternalGrainFactory.GetSystemTarget<TGrainInterface>` | `RpcClusterClient` delegation | ☑ moot | — | Vanishes with the P1 `IInternalClusterClient` removal. |

## 4. TFM constraints

- `src/Rpc` targets **net8.0** today; stock Orleans 10.2.1 ships net8.0 + net10.0 assets, so the
  packages line up.
- `[UnsafeAccessorType]` requires the **.NET 10 runtime + ref pack** — not available to a net8.0
  asset even when running on .NET 10 (a name-matched polyfill is undocumented/unsupported).
- Plan: multi-target **`net8.0;net10.0`**. net10 asset uses accessors (zero overhead); net8 asset
  uses cached-delegate reflection. After the P1/P2 restructure, every remaining internal access is
  a *cold path* (activation, manifest build, provider construction), so the net8 reflection
  fallback has no per-call cost on the RPC hot path.
- NativeAOT/trimming: both accessor attributes are AOT-safe; the reflection fallbacks and any
  `DispatchProxy` bridge are not. If AOT matters later, the net10 asset is the AOT story.

## 5. Recommendation: GO (restructure + thin accessor layer)

The fork exists for exactly one reason — IVT — and the inventory shows IVT is doing very little
irreplaceable work. Recommended shape:

1. **De-internalize (the bulk, no accessors involved, works on net8):** delete the `IRuntimeClient`
   implementations and internal-interface registrations; reimplement `RpcGrainFactory`
   (`IGrainFactory`), proxy-type lookup (`TypeManifestOptions.InterfaceProxies`), manifest building,
   mapping cache, `AsyncEnumerable<T>`; audit the copied DI blocks and delete what RPC never
   resolves. Everything RPC builds on afterwards is public: `GrainReference`/`GrainReferenceShared`,
   `GrainReferenceActivator` + `IGrainReferenceActivatorProvider`, `IGrainReferenceRuntime`,
   `GrainInterfaceTypeToGrainTypeResolver`, manifest/properties-provider SPI, serializer SPI.
2. **Accessor/reflection shim** (one small `OrleansInternals` static class, multi-targeted):
   `RuntimeContext` set/reset (+ startup self-check that fails loudly if a future Orleans release
   moves it). Everything else on the P3 list is avoidable or reimplementable.
3. **Package flip:** `Granville.Rpc.*` references `Microsoft.Orleans.*` directly; delete shims,
   assembly-redirect machinery, and most of the D11 script surface; the Shooter and future samples
   consume official Orleans + `Granville.Rpc` from the local feed / nuget.org.
4. **Canary:** keep `granville/test/fork-exit-spike` green against each new stock Orleans release
   as part of the 2.3 sync routine — accessor/reflection bindings fail at runtime, not compile
   time, so the probe is the early-warning system.

**Sequencing with the 10.2.x bump (2.2):** do the de-internalization refactor *first, on 9.1.2*
(it's testable against the existing suite and the internal surface is identical in 10.2.1), then
the bump becomes a normal dependency upgrade instead of a fork merge. If 2.2 is attempted first,
every one of the ~165 internal-access sites is merge-conflict surface.

**Effort estimate** (focused days, AI-assisted; excludes the 2.2 bump itself):

| Step | Est. |
|---|---|
| De-internalize client (`GrainFactory`/provider/DI audit) | 2–3 d |
| De-internalize server (manifest, mapping cache, DI audit) | 2–3 d |
| `OrleansInternals` shim + `net8.0;net10.0` multi-target + startup self-check | 1 d |
| Package flip, machinery deletion (bulk of D11), sample repointing | 2–4 d |
| Test/validation passes (existing suite + probe canary wiring) | 1–2 d |
| **Total** | **8–13 d** |

Payoff (from ROADMAP §Total): per-release sync drops from ~1–2 weeks (rebuild-fork) to ~1–2 days
(dependency bump), and the Phase 5 upstream pitch upgrades from "grant us access" to "bless this
~5-API surface" — with `RuntimeContext` as essentially the only ask that matters.

**What would flip this to NO-GO:** none of the probed mechanisms failing (they didn't), or the
de-internalization turning out to need Orleans' single-threaded scheduler semantics (it doesn't —
1.5 built RPC's own execution model precisely to avoid that).

---

## Appendix A — probe results (2026-07-11)

`granville/test/fork-exit-spike`, SDK 10.0.301. Full matrix green:

| Check | net8.0 / 9.1.2 | net10.0 / 9.1.2 | net10.0 / 10.2.1 |
|---|---|---|---|
| `GrainReference.Runtime` getter — `[UnsafeAccessor]` | PASS | PASS | PASS |
| `RuntimeContext` set/current/reset — reflection | PASS | PASS | PASS |
| `RuntimeContext` set/current/reset — `[UnsafeAccessorType]` | n/a | PASS | PASS |
| `RpcProvider` ctor + `TryGet` — reflection | PASS | PASS | PASS |
| `RpcProvider` ctor + `TryGet` — `[UnsafeAccessorType]` | n/a | PASS | PASS |
| `InterfaceToImplementationMappingCache` ctor — accessor | n/a | PASS | PASS |
| internal `IRuntimeClient` instance — `DispatchProxy` | PASS | PASS | PASS |
| `GrainFactory` ctor w/ proxy through internal-interface param — accessor | n/a | PASS | PASS |
| internal type registered/resolved via DI — reflection `Type` | PASS | PASS | PASS |
| closed-generic `AsyncEnumerable<string>` — reflection | PASS | PASS | PASS |
| closed-generic `AsyncEnumerable<string>` — accessor | n/a | throws `MissingMethodException` (expected, documented limit) | same |
| `GrainVersionManifest` ctor + `GetLocalVersion` — reflection (added WP-R step 1) | PASS | PASS | PASS |
| `GrainVersionManifest` ctor + `GetLocalVersion` — accessor (added WP-R step 1) | n/a | PASS | PASS |
| `SiloManifestProvider` in **Orleans.Runtime.dll** — ctor + `SiloManifest` accessor (added WP-R step 1; ALC/TPA resolution probe) | n/a | PASS | PASS |

## Sanity-check notes (2026-07-11, WP-G Stage 2)

Independent re-run of the probe reproduces Appendix A exactly — all three matrix cells green
(net8.0/9.1.2 on runtime 8.0.28; net10.0/9.1.2 and net10.0/10.2.1 on runtime 10.0.9, SDK 10.0.301),
including the negative `MissingMethodException` check. The runtime capabilities the recommendation
leans on are real and present today, not aspirational: `[UnsafeAccessorType]` compiles and binds on
net10, `Microsoft.Orleans.* 10.2.1` restores with net8.0+net10.0 assets, and
`TypeManifestOptions.InterfaceProxies` (load-bearing for the `RpcProvider` reimplementation) is a
public property in stock Orleans. The ✅/☑/🔨 verdict discipline is honest — no API that turned out
unreachable is glossed; the two that are (closed-generic `AsyncEnumerable<T>`, the nested-struct
`Entry`) are called out and routed to reimplementation. **The GO conclusion holds.** Three
qualifications for whoever picks up the migration:

1. **The probe only covers `Orleans.Core` / `Orleans.Core.Abstractions`.** It never references
   `Microsoft.Orleans.Runtime`, where every server-side internal lives (`SiloManifestProvider`,
   `GrainVersionManifest`, `TimerRegistry`, the statistics/timer DI blocks). This doesn't change the
   verdict — those rows are all 🔨 *restructure*, so no accessor is needed for them — but the one
   server-side row that is ☑ rather than ✅ (`GrainVersionManifest.GetLocalVersion`) is asserted, not
   verified, and `[UnsafeAccessorType]` resolves through the requesting assembly's ALC/TPA. If any
   accessor ends up pointed at `Orleans.Runtime`, probe it before budgeting it.
   *Resolved (WP-R step 1, 2026-07-11):* the probe now references `Microsoft.Orleans.Runtime` and
   both concerns check out green against 9.1.2 and 10.2.1 — `GrainVersionManifest.GetLocalVersion`
   works via accessor (the type turns out to live in `Orleans.Core`, namespace
   `Orleans.Runtime.Versions`), and an accessor pointed at an internal type physically inside
   `Orleans.Runtime.dll` (`SiloManifestProvider` ctor + property) resolves fine through the TPA.
   The exit implementation nevertheless *reimplements* the version lookup from public
   `GrainManifest` properties rather than shimming it, since shimming would also require keeping an
   internal type in DI (P2).
2. **§5 step 4 ("package flip, machinery deletion — bulk of D11", 2–4 d) is WP-K's scope, not
   additional to it.** WP-K's prompt already gates on this doc ("if the fork exit is a go,
   consolidate only what survives"). Budget it once, in WP-K — the fork exit's own cost is closer to
   6–9 d.
3. **The §5 sequencing note conflicts with WP-H as currently written, and slightly understates it.**
   WP-H's prompt is a *fork merge* (add `upstream` remote, merge the v10.2.x tag, resolve conflicts,
   fix ArcBuffer/codec breaks) — exactly the approach this doc argues against. Resequencing so
   de-internalization lands first is right, but note what that does and does not buy: it removes the
   ~165-site *merge-conflict* surface, not the Orleans 10 *serialization API break* surface, which
   RPC still eats either way. "The bump becomes a normal dependency upgrade" is true of the fork
   mechanics, not of the ArcBuffer work.

On the estimate: 8–13 focused AI-assisted days is plausible at the **top** of the range, with
"Test/validation passes, 1–2 d" the likeliest underestimate — the P1 work (reimplementing
`RpcGrainFactory`, the manifest provider, the mapping cache) is behavior-changing, and unlike the
accessor layer it is entirely unprobed. The probe validates the 20% that was in doubt; the 80% that
carries the schedule risk rests on code reading.

## Appendix B — sources

- `UnsafeAccessorAttribute` remarks (kinds, signature match, generics since .NET 9):
  learn.microsoft.com/dotnet/api/system.runtime.compilerservices.unsafeaccessorattribute
- `UnsafeAccessorTypeAttribute` (net10.0 GA; parameter/return placement, string syntax):
  learn.microsoft.com/dotnet/api/system.runtime.compilerservices.unsafeaccessortypeattribute;
  proposal dotnet/runtime#90081; impl PR dotnet/runtime#114881
- Field-accessor gap dotnet/runtime#119664; ALC/TPA resolution dotnet/runtime#126933;
  generic form/index rules: dotnet/runtime `docs/design/features/unsafeaccessors.md`,
  breaking change "Altered UnsafeAccessor support for closed generics" (.NET 9)
- DispatchProxy + internal interfaces (IgnoresAccessChecksTo): dotnet/runtime#30917
- Orleans package TFMs/versions: nuget.org/packages/Microsoft.Orleans.Core (10.2.1, net8.0+net10.0)
- Inventory harness + Roslyn diagnostics methodology: this spike (see §1); raw error lists were
  generated from `src/Rpc` sources against stock 9.1.2 packages.
