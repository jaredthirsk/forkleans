Fix commits: 6fa13e4b2..694e30331

# Validation 1 — adversarial review of the fork exit (WP-R / ROADMAP 2.1b)

**Change:** `exit-orleans-fork`
**Commits reviewed:** `f69d4bf01` (implementation), `d5c99dec1` (fork pipeline opt-in), `7eed0e590` (docs)
**Reviewer:** automated adversarial pass, 2026-07-11
**Grounding docs:** `openspec/changes/exit-orleans-fork/{proposal,design,tasks}.md`,
`granville/docs/FORK-EXIT-SPIKE.md` (incl. Sanity-check notes)

## Fix-pass disposition (2026-07-11)

Every finding was independently re-verified before any change: F1, F2, and F9 were reproduced
with a scratch console app against the real RPC client container (identical output to the
proofs below); F3 was reproduced structurally by packing `Orleans.Rpc.Abstractions` in both
flavors; F4–F8, F10, F11 were confirmed by code inspection against the cited lines. No finding
was disputed — the review's claims all held.

| Finding | Disposition |
|---|---|
| F1 (HIGH, `"Rpc"`-name contract) | **Fixed.** The substring heuristic is deleted, and per the fix-pass addendum the deleted Orleans fallback was *not* restored in kind: binding is now explicit — each host owns a keyed (`"rpc"`) `GrainReferenceActivator` containing exactly the RPC provider, which binds every grain/interface pair (proxy-backed when a generated proxy exists); coexistence relies on the keyed-DI boundary, never type names (design D-12). No RPC provider or reference runtime is registered unkeyed anymore. Regression-tested end-to-end with `TestApp.Contracts.IPlainNamedGrain` (no `"Rpc"` anywhere in the fq name): `ReferenceBindingTests.PlainNamed_Interface_Binds_And_Dispatches_EndToEnd` + the `GetGrain<T>(GrainId)` deserialization-shaped path. |
| F2 (HIGH, `GrainCancellationToken` DI failure) | **Fixed** — option (b), explicit unsupported-with-clear-error (design D-13). Both hosts register `GrainCancellationTokenNotSupportedCodec` via `TypeManifestOptions.FieldCodecs` (which deterministically overrides the `Serializers`-discovered Orleans codec in `CodecProvider.ConsumeMetadata`); (de)serialization now throws `NotSupportedException` naming the type and pointing at `CancellationToken`. Rationale for (b) over an accessor bridge: a bridge restores only serialization — propagation runs over `ICancellationSourcesExtension` silo messaging RPC lacks (and the fork's server never registered the extension), so fork-era behavior was a silent trap, not support. Moved to the proposal's BREAKING list; the false "never supported" assertion and the D-8 row are corrected; choice recorded for WP-P's cancellation design in D-13. The copier path was also probed: `DeepCopier.Copy(token)` works (no DI failure), so only the codec needed intercepting. Test: `ReferenceBindingTests.GrainCancellationToken_Fails_With_Clear_Unsupported_Error`. |
| F3 (HIGH, package identity collision) | **Fixed.** Stock-flavor packs now carry a `-stock` prerelease suffix (`src/Rpc/Directory.Build.props`, design D-14): `dotnet pack` default → `Granville.Rpc.*.9.1.2.204-stock.nupkg` with `Microsoft.Orleans.* 9.1.2` deps and `lib/net10.0`; `-p:UseGranvilleOrleans=true` → plain `9.1.2.204` with `Granville.Orleans.*` deps, unchanged for the Shooter pin. Verified by packing `Orleans.Rpc.Abstractions` both ways and diffing the nuspecs. WP-K drops the suffix when it deletes the fork flavor. *[Correction (validation-2 G2, 2026-07-12): "`lib/net10.0`" for the stock flavor is right, but "unchanged for the Shooter pin" was wrong — a freshly packed fork flavor is also `lib/net10.0` (the TFM is unconditional), so a regenerated `9.1.2.204` cannot be restored by the net9.0 Shooter; the published `9.1.2.204` artifacts only work because they predate the fork exit and still carry `lib/net8.0`. See validation-2 G1/G2 and corrected design D-14.]* |
| F4 (MEDIUM, co-hosted DI hijack) | **Fixed for the two cited vectors; residual hazard documented and deferred to ROADMAP 2.4.** The always-true `RpcServerGrainReferenceActivatorProvider` is no longer registered as an unkeyed `IGrainReferenceActivatorProvider` (it lives only inside the keyed activator), and `RpcServerGrainReferenceRuntime` is no longer registered as the unkeyed `IGrainReferenceRuntime` (concrete + keyed `"rpc"` only) — so an RPC-server-first registration order can no longer install a throwing runtime or a greedy provider into an Orleans host's activator chain. Residual: the unkeyed `GrainReferenceActivator`/`IGrainFactory` `TryAdd` aliases remain first-registration-wins for standalone-host compatibility (public Orleans components resolve them lazily); that ordering hazard is written down in design D-12 and is ROADMAP 2.4's scope (keyed-only when Orleans present, fail-fast diagnostic). |
| F5 (MEDIUM, version/`Unordered` dropped server-side) | **Fixed.** The server activator provider now stamps `GrainReferenceShared` with the manifest interface version (new server-side `RpcInterfaceVersionProvider`, keyed-manifest-backed) and `InvokeMethodOptions.Unordered` from the grain's `unordered` property, mirroring Orleans' `GrainReferenceActivatorProvider` (via `TryGetGrainProperties`, so unknown grain types stay `None` instead of throwing). Test: `ReferenceBindingTests.ServerSide_Reference_Carries_Manifest_Interface_Version` (`[Version(3)]`). Note: the *client* stamping `InvokeMethodOptions.None` is pre-existing fork behavior (the fork-era client RPC provider also used `None` for every `"Rpc"`-named interface), not a regression of this change; both options remain wire-latent as the finding says. |
| F6 (MEDIUM, wrong-typed reference on missing proxy) | **Fixed.** A typed server-side reference request whose interface has no generated proxy now throws `InvalidOperationException` naming the interface and grain type and pointing at Orleans code generation, instead of returning an `RpcServerGrainReference` that surfaces as `InvalidCastException` at the call site. Untyped (default-interface) references keep the plain activator. Test: `ReferenceBindingTests.ServerSide_Missing_Proxy_Fails_With_Actionable_Error`. |
| F7 (LOW, silent `DeleteObjectReference`) | **Fixed.** `DeleteObjectReference` now throws `NotSupportedException` like `CreateObjectReference` in all three implementations (client `RpcGrainFactory`, server `RpcGrainFactory`, `RpcClusterClient`), matching design D-1. Test: `ReferenceBindingTests.Observer_Apis_Throw_NotSupported_On_Both_Halves`. |
| F8 (LOW, design.md vs code) | **Fixed (docs).** D-4's "dispatches through the server's local `RpcCatalog` activation path" clause is struck (the runtime throws, as the code does); D-5 now describes the actual `Cast` behavior under the new binding model (client: proxy or plain-reference fallback; server: actionable no-proxy error). |
| F9 (LOW, `MigrationContext.SerializationHooks`) | **Accepted / noted, per the review's own recommendation.** Reproduced alongside F2. Not fixed: RPC has no dehydration/rehydration path, the RPC server never registered the hooks even pre-fork, and nothing in an RPC process serializes `MigrationContext`. The D-8 row now records the lazy-codec caveat so the audit method's blind spot is documented; F2+F9 were confirmed as the complete set of `[RegisterSerializer]`/`[SerializationCallbacks]` casualties by the review's own sweep. |
| F10 (LOW, commit-message claim) | **Recorded; not amendable.** The commit message of `f69d4bf01` is history and cannot be corrected in place. The accurate record is this review + this disposition: `Orleans.sln` has zero compile errors under SDK 10 but fails NuGet audit (`NU1902`/`NU1903`, MessagePack) in `src/Orleans.Serialization.MessagePack` and `test/Benchmarks` under `TreatWarningsAsErrors=true` — pre-existing at `404b33974`, unrelated to the fork exit. Fixing the audit failures is upstream-hygiene work outside this change's scope. |
| F11 (LOW, `Updates` iterator hangs without a token) | **Accepted / noted, per the review's own recommendation.** Behavior-faithful to the fork's never-updating `AsyncEnumerable<T>` configuration and currently dead code (no consumer of `IClusterManifestProvider.Updates` in `src/Rpc` or any Orleans type RPC registers). WP-P's streaming rework owns this path; revisit there if `Updates` gains a consumer. |

Regression tests for the fix pass live in `test/Rpc/Orleans.Rpc.Tests/ReferenceBindingTests.cs`
(with `TestApp.Contracts.IPlainNamedGrain` / `TestApp.Grains.PlainNamedGrain` deliberately
outside any `"Rpc"`-containing namespace, so the suite is no longer structurally blind to F1's
class of bug). Full `test/Rpc` suite re-run against stock packages as the fix-pass gate:
`Granville.Rpc.Tests` **132 passed / 2 failed / 1 skipped of 135 total** (129 baseline + 6 new)
— the 2 failures are exactly the two documented environment-flaky reconnection tests
(`Exhausted_Attempts_Transition_To_Failed_And_Clean_Up`,
`Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces`) with their known signature
(`Failed` never fires within 60 s because UDP connects to the dead port don't fail fast on this
box; per the recorded baseline they flip between passing and failing across runs on identical
code) — `Orleans.Rpc.Security.Tests` **12/12**. The fork flavor (`UseGranvilleOrleans=true`)
re-verified to compile, and both pack flavors inspected (F3).

## Verdict

The **mechanism** of the fork exit is real and holds up under adversarial verification: `src/Rpc`
genuinely compiles against official `Microsoft.Orleans.* 9.1.2` from nuget.org with zero internal
access outside `OrleansInternals`, the accessor shim fails loudly at startup exactly as claimed,
the suite is green on both flavors, and the reimplemented `RpcGrainFactory` / proxy providers /
manifest providers / version provider are faithful to the Orleans originals (I diffed them
line-by-line; grain-id addressing is byte-for-byte identical).

The **claim of behavior parity is false at the seams.** The reimplemented classes are fine; what
broke is what was *deleted around* them. Three findings are regressions the test suite is
structurally incapable of catching, two of them proven with running repros:

1. Granville RPC now **silently requires the substring `"Rpc"` in a grain interface's
   fully-qualified name**. Without it, reference creation throws. Proven. Every test interface and
   every Shooter interface happens to satisfy this via its *namespace*, which is why CI is green.
2. `GrainCancellationToken` — a **public** Orleans API — now throws
   `InvalidOperationException` on first (de)serialization, because Orleans' own
   `[RegisterSerializer]` codec for it is activated lazily through `ActivatorUtilities` and needs
   the `IGrainCancellationTokenRuntime` the DI audit deleted. Proven in the real RPC client
   container. This is the "lazily resolved registration" the audit was supposed to catch, and it
   is **unfixable post-fork-exit** without another accessor (the interface is `internal`).
3. `Granville.Rpc.* 9.1.2.204` now means **two mutually-incompatible things** depending on which
   flavor built it — same package id, same version, different TFM and different Orleans
   dependencies. A plain `dotnet pack` poisons the local feed and the NuGet global cache.

None of these block the direction; all of them should be closed (or explicitly accepted and
documented) before this is called done.

---

## Verification performed

### (1) Roslyn `GetDiagnostics()` compile against stock packages — **PASS**

Method (per the spike's Appendix caveat that `csc` stops before method-body binding when
declaration errors exist): for each `src/Rpc` project I dumped the real `csc` command line
(`-p:ProvideCommandLineArgs=true` + a `CustomAfterMicrosoftCommonTargets` target writing
`@(CscCommandLineArgs)`), parsed it with `CSharpCommandLineParser`, rebuilt the
`CSharpCompilation` from the exact source + reference + analyzer set, ran the Orleans source
generators via `CSharpGeneratorDriver`, and called `Compilation.GetDiagnostics()` — which binds
*every* method body regardless of declaration errors.

| Project | Errors |
|---|---|
| `Orleans.Rpc.Abstractions` | 0 |
| `Orleans.Rpc.Sdk` | 0 |
| `Orleans.Rpc.Security` | 0 |
| `Orleans.Rpc.Client` | 0 |
| `Orleans.Rpc.Server` | 0 |
| `Orleans.Rpc.Transport.LiteNetLib` | 0 |
| `Orleans.Rpc.Transport.Ruffles` | 0 |

Supporting checks:

- **The references are genuinely stock.** Every project's `csc` line resolves
  `microsoft.orleans.{core,core.abstractions,runtime,serialization,serialization.abstractions}/9.1.2`
  from the nuget.org cache — not the `-granville-shim` builds, not `Granville.Orleans.*`. Codegen
  and analyzers are `microsoft.orleans.{codegenerator,analyzers}/9.1.2` for all seven projects.
- **The compile is genuinely accessibility-constrained.** Stock `Orleans.Core.dll` 9.1.2 contains
  no `InternalsVisibleTo` for any Granville assembly (no `Granville`-named string exists in the
  binary at all).
- **Positive control: the harness detects internal access.** Adding one line touching
  `Orleans.Runtime.RuntimeContext.Current` to `Orleans.Rpc.Client` makes the pass report
  `CS0122: 'RuntimeContext' is inaccessible due to its protection level`. So "0 errors" is a real
  signal, not a silent no-op. (Control file removed afterwards.)
- **Internal access really is confined to the shim.** `[UnsafeAccessor]` appears only in
  `src/Rpc/Orleans.Rpc.Server/Runtime/OrleansInternals.cs`. The two `BindingFlags.NonPublic` sites
  (`RpcGrainReferenceActivatorProvider.cs:132`, `RpcServerGrainReferences.cs:144`) reflect over
  the *code-generated proxy constructor in the consumer's own assembly* — exactly what Orleans'
  own `GrainReferenceActivator` does — not over Orleans internals.

> Build-hygiene note (not a finding): a `dotnet msbuild -t:Rebuild` **without restore** against a
> stale fork-era `project.assets.json` will happily compile `src/Rpc` against `Granville.Orleans.*`
> and produce a green build. I hit this and briefly mistook it for a real defect. Normal
> `dotnet build` restores and is unaffected, but it is worth knowing that a stale `obj/` silently
> re-forks the build.

### (2) Full `test/Rpc` suite, both flavors — **PASS, parity confirmed**

| Flavor | `Granville.Rpc.Tests` | `Orleans.Rpc.Security.Tests` |
|---|---|---|
| Stock (default; `Microsoft.Orleans.* 9.1.2`) | **128 passed / 0 failed / 1 skipped** (129 total) | 12 / 12 |
| Fork (`-p:UseGranvilleOrleans=true`) | **128 passed / 0 failed / 1 skipped** (129 total) | 12 / 12 |

- Identical totals; **no newly skipped tests**. The single skip is the pre-existing
  `TransportStressTests.Ruffles_Many_Concurrent_Clients_…`.
- The fork run was verified to actually load the forked assemblies (`Granville.Orleans.Core.dll`
  et al. in the test output); the stock run deploys only `Orleans.*.dll`.
- The commit message reports "126 passed / 1 skipped … including its 2 pre-existing
  environment-timing reconnection failures". On this box today those two reconnection tests
  **passed** on both flavors (128/0/1). Total test count is identical either way, so nothing
  disappeared — the 2 tests are simply flaky-by-environment, consistent with the known baseline.

Also verified (a claim in the commit message, not in the prompt): **`Orleans.sln` still compiles
under SDK 10** — zero compile errors. It does *not* "build" though: `src/Orleans.Serialization.MessagePack`
and `test/Benchmarks` fail with 22 `NU1902`/`NU1903` MessagePack vulnerability-audit errors
(`TreatWarningsAsErrors=true`). This is **pre-existing and unrelated** — I reproduced it at the
pre-change commit `404b33974` under SDK 8.0.422. See F10.

### (3) Startup self-check sabotage — **PASS, fails loudly**

`OrleansInternals.VerifyAccessible()` is the first statement in `RpcServerHostedService.StartAsync`,
before the lifecycle starts (so before the transport listens or any grain activates). I sabotaged
both binding dimensions and ran a server-booting test:

| Sabotage | Result |
|---|---|
| Accessor member renamed (`Name = "SetExecutionContext_RENAMED_BY_ORLEANS"`) | Host startup fails: `InvalidOperationException: Granville RPC could not bind to the Orleans internal member 'Orleans.Runtime.RuntimeContext.SetExecutionContext(…)' …` → inner `MissingMethodException` |
| Internal **type** renamed (`RuntimeContextV2`) | Host startup fails: same `InvalidOperationException` → inner `TypeLoadException: Could not resolve type 'Orleans.Runtime.RuntimeContextV2' in assembly 'Orleans.Core.Abstractions'` |

In both cases the failure is `Hosting failed to start` — a clear, member-naming exception at
startup, **not** a latent `MissingMethodException` mid-request. All three accessors
(`SetExecutionContext`, `ResetExecutionContext`, `get_Current`) are exercised by the two `Verify`
blocks. The check is server-only, which is correct: the client has no internal access at all
after D-1..D-9.

### (6) net10.0-only — **PASS**

All 19 `.csproj` under `src/Rpc` + `test/Rpc` declare `<TargetFramework>net10.0</TargetFramework>`;
no `net8.0`/`net9.0`/`netstandard` TFM remains. There is **no** `#if NET8_0`/`NET10_0_OR_GREATER`
conditional compilation and **no** reflection fallback anywhere in `src/Rpc`. The only `#if` in
the tree are `GRANVILLE_ORLEANS` (fork flavor, in `OrleansInternals.cs`) and one `#if DEBUG` in a
transport. Clean.

### (4) and (5) — see findings F1–F6 and F9 below.

---

## Findings

Ranked by severity. Nothing has been fixed.

### F1 — HIGH · Granville RPC now silently requires `"Rpc"` in the grain interface's fully-qualified name (regression; proven)

**Where:** `src/Rpc/Orleans.Rpc.Client/RpcGrainReferenceActivatorProvider.cs:58` (the
`interfaceTypeStr.Contains("Rpc", StringComparison.Ordinal)` heuristic) and `:98-102` (declines
otherwise), combined with `src/Rpc/Orleans.Rpc.Client/Hosting/DefaultRpcClientServices.cs:83`,
which now registers **only** `RpcGrainReferenceActivatorProvider`.

**What changed.** Pre-commit, `DefaultRpcClientServices` registered *three* providers in order
(`f69d4bf01^:…/DefaultRpcClientServices.cs:123-125`): RPC's, then Orleans'
`GrainReferenceActivatorProvider`, then `UntypedGrainReferenceActivatorProvider`. When the RPC
provider declined a non-`"Rpc"` interface, Orleans' provider claimed it — and because Orleans'
provider binds `_serviceProvider.GetRequiredService<IGrainReferenceRuntime>()`
(`src/Orleans.Core/GrainReferences/GrainReferenceActivator.cs:334`), which in an RPC container is
`RpcGrainReferenceRuntime`, the resulting reference **dispatched over RPC and worked**. All of
Orleans' provider's DI dependencies were satisfied pre-commit (`RpcProvider` →
`OrleansRpcProviderAdapter`, unkeyed `GrainPropertiesResolver`, unkeyed `GrainVersionManifest` —
lines 129/150/208), so this was a live path, not dead code.

The design table (`design.md`, D-8) disposes of those two providers as *"fallback activation →
delete (RPC provider only)"* and the proposal justifies it by saying the old references *"only
half-worked over the RPC transport."* **That justification is false** — they worked, because the
shared runtime resolved to the RPC runtime.

**Proof.** Two grain interfaces in a scratch consumer, identical except for the namespace,
against the real RPC client container (`GetGrain<T>(GrainId)`, which goes straight to the
activator chain):

```
FAIL MyApp.Grains.IOrderGrain       (no 'Rpc' in fq name)
       -> InvalidOperationException: Unable to find an IGrainReferenceActivatorProvider
          for grain type ordergrain
OK   MyApp.RpcGrains.IOrderRpcGrain (has 'Rpc')
       -> Proxy_IOrderRpcGrain
```

**Failure scenario.** Any consumer whose grain interfaces are named conventionally —
`namespace MyApp.Grains; public interface IOrderGrain : IGrainWithStringKey` — gets
`InvalidOperationException` on `GetGrain<IOrderGrain>(...)`. Also reachable via deserialization:
`GrainReferenceCodec.ConvertFromSurrogate` → `IGrainFactory.GetGrain(grainId, interfaceType)` →
same throw, for any grain reference passed as an argument or return value. The error message
never mentions the naming rule, so the consumer has no path to the cause.

**Why CI is green.** The substring test runs against the whole `GrainInterfaceType` id, which
includes the namespace. Every test interface is in `Granville.Rpc.TestGrainInterfaces` and every
Shooter interface in `Shooter.Shared.RpcInterfaces` — the heuristic is satisfied *accidentally, by
namespace*, everywhere in the repo. The suite is structurally incapable of catching this.

**Note.** The heuristic itself pre-dates this change (it exists for Orleans-coexistence). What
this change did is remove the safety net beneath it and thereby promote a soft convention into a
hard, undocumented, fatal contract on every consumer.

### F2 — HIGH · `GrainCancellationToken` (public Orleans API) now throws at first (de)serialization — the DI audit's one real miss (proven)

**Where:** `IGrainCancellationTokenRuntime` was deleted from both hosts
(`DefaultRpcClientServices.cs`, twice; `DefaultRpcServerServices.cs`) — it is registered **nowhere**
in `src/Rpc` today. The D-8 row reads *"`IGrainCancellationTokenRuntime` … Consumed by RPC? **no**
→ delete."* That cell is wrong.

**The resolution site the audit missed** is not constructor injection into anything RPC registers
— it is Orleans' own codec, activated lazily:

- `src/Orleans.Core/Runtime/GrainCancellationTokenRuntime.cs:71-77` —
  `[RegisterSerializer] internal class GrainCancellationTokenCodec : … { public GrainCancellationTokenCodec(IGrainCancellationTokenRuntime runtime, …) }`
- Both hosts call `services.AddSerializer(...)`, which walks referenced assemblies and lands
  `GrainCancellationTokenCodec` in `TypeManifestOptions.Serializers` as a **type**, so nothing
  fails at container build.
- On first request for a codec for `GrainCancellationToken`,
  `src/Orleans.Serialization/Serializers/CodecProvider.cs:484-490` does
  `_serviceProvider.GetService(type)` → null → **`ActivatorUtilities.CreateInstance(...)`** →
  tries to resolve `IGrainCancellationTokenRuntime` → throws.

**Proof — in the real Granville RPC client container** (not a synthetic serializer container):
`Host.CreateApplicationBuilder().UseOrleansRpcClient(rpc => rpc.ConnectTo(...).UseLiteNetLib())`,
then ask `CodecProvider` for the codec:

```
RPC client container built OK.
FAIL IFieldCodec<GrainCancellationToken>
     -> InvalidOperationException: Unable to resolve service for type
        'Orleans.Runtime.IGrainCancellationTokenRuntime' while attempting to activate
        'Orleans.Runtime.GrainCancellationTokenCodec'.
```

**Failure scenario.** Any RPC grain interface method with a `GrainCancellationToken` parameter —
`Task<int> DoWork(GrainCancellationToken token)` — throws `InvalidOperationException` on the
client at first serialization and on the server at first deserialization. `GrainCancellationToken`
is public API in `Orleans.Core.Abstractions`; consumers can and do use it. Pre-commit the
registration existed on both sides and the codec activated.

**Why CI is green.** No interface in `test/Rpc` or `granville/samples/Rpc` takes a
`GrainCancellationToken` (zero occurrences).

**Why this is worse than a normal deletion.** `IGrainCancellationTokenRuntime` is `internal`
(`src/Orleans.Core.Abstractions/Runtime/IGrainCancellationTokenRuntime.cs:11`), so it **cannot
simply be re-registered** after the fork exit. Restoring it needs another entry in the
"irreducible remainder" (an accessor/`DispatchProxy` bridge), or `GrainCancellationToken` must be
declared unsupported *and fail with a message that says so* rather than a raw DI error. The
proposal asserts "`GrainCancellationToken` was never supported over RPC" — that assertion is not
substantiated anywhere and the pre-commit registrations suggest otherwise. Either way this belongs
in the BREAKING list with a clear error, not in a "delete, unused" table row. (The server also
dropped `CancellationSourcesExtension`, the cancel-*propagation* half, so even fixing the codec
would restore serialization only.)

**Class of bug, not an isolated one.** The audit's method — "search for `GetService`/ctor
injection" — cannot see `CodecProvider`'s `ActivatorUtilities` path. See F9 for the second
instance found by the same reasoning.

### F3 — HIGH · `Granville.Rpc.* 9.1.2.204` is now two mutually-incompatible packages with the same id and version

`granville/scripts/build-granville-rpc-packages.ps1` is the **only** packaging path, and
`d5c99dec1` made it pass `-p:UseGranvilleOrleans=true` — so every package the repo produces is
still fork-flavored. But `dotnet pack` with no flags is now the *default* flavor and produces a
package with the **same file name and version** and completely different contents:

| | `Artifacts/Release/Granville.Rpc.Client.9.1.2.204.nupkg` (fork flavor, what Shooter consumes) | plain `dotnet pack` (stock flavor) |
|---|---|---|
| lib | `lib/net8.0/` | `lib/net10.0/` |
| Orleans deps | `Granville.Orleans.Core 9.1.2.204`, `Granville.Orleans.Serialization 9.1.2.204`, … | `Microsoft.Orleans.Core 9.1.2`, `Microsoft.Orleans.Serialization 9.1.2` |

(Both verified by unzipping the nuspec. The good news: the stock-flavor pack is *correct* — the
`-granville-shim` rewrite target correctly does not fire — so the fork exit is package-viable.)

**Failure scenario.** A developer runs `dotnet pack src/Rpc/Orleans.Rpc.Client -o Artifacts/Release`
(the now-default flavor, e.g. to test the exit). It silently overwrites the fork-flavored feed
package, and NuGet's global cache (`~/.nuget/packages/granville.rpc.client/9.1.2.204/`, already
populated) keys on id+version, so whichever extraction landed first wins for that machine.
`Shooter` (net9.0, pinned to `9.1.2.204`) then either fails restore with `NU1202` (no net9.0-compatible
asset in a net10.0-only package) or silently links against a different Orleans. The two flavors
need distinct package identity (a version suffix, or a distinct id) before both can exist.

### F4 — MEDIUM · Server-side DI now hijacks Orleans in co-hosted processes, order-dependently

Two changes make the RPC server greedy where it used to defer:

- `DefaultRpcServerServices.cs:86` changed from `TryAddSingleton<IGrainReferenceRuntime, GrainReferenceRuntime>()`
  (Orleans' own type — identical to what Orleans registers, so order was immaterial) to
  `TryAddSingleton<IGrainReferenceRuntime, RpcServerGrainReferenceRuntime>()`, whose
  `InvokeMethodAsync` **always throws** `NotSupportedException`
  (`src/Rpc/Orleans.Rpc.Server/Runtime/RpcServerGrainReferences.cs:42-49`).
- `RpcServerGrainReferences.cs:96-107` — `RpcServerGrainReferenceActivatorProvider.TryGet`
  **unconditionally returns `true`** for every `(grainType, interfaceType)` pair. Orleans'
  provider returns `false` when no proxy exists, which is what lets a later provider handle it.
  It is registered unkeyed (`DefaultRpcServerServices.cs:89`).

`TryAdd` means first-registration-wins. `granville/samples/Rpc/Shooter.ActionServer/Program.cs`
co-hosts an Orleans **client** (line 153) and an RPC **server** (line 373) in one container, and
is safe only *by accident of ordering* (Orleans first). A consumer who calls `UseOrleansRpc`
**before** `UseOrleansClient` gets `RpcServerGrainReferenceRuntime` as *the* `IGrainReferenceRuntime`
for the whole process, and every Orleans grain call throws `NotSupportedException`. Pre-commit
this could not happen. Exposure is deferred (samples stay on pinned fork packages until WP-K) but
WP-K will land on it. The keyed-only DI cleanup (ROADMAP 2.4 / D7) is the real fix.

### F5 — MEDIUM · Server-side references drop interface version and `Unordered` (hardcoded)

`src/Rpc/Orleans.Rpc.Server/Runtime/RpcServerGrainReferences.cs:117,119` hardcodes
`interfaceVersion: 0` and `InvokeMethodOptions.None`. Orleans' provider
(`GrainReferenceActivator.cs:325-335`) computes `interfaceVersion` from
`GrainVersionManifest.GetLocalVersion(interfaceType)` and sets `InvokeMethodOptions.Unordered`
from the `unordered` grain property. The pre-commit server used Orleans' provider, so it had both.

Ironically this got *worse* as a side effect of D-6: the change **added** `[Version]` stamping
(`RpcMetadataProviders.cs:124-141`), so the manifest now carries a real interface version that
the server activator then discards. Scenario: `[Version(3)] interface IFooRpcGrain`; server-side
`GetGrain<IFooRpcGrain>(k)` yields a reference with `InterfaceVersion == 0` (Orleans: 3).

Currently **latent**, not a live wire bug — `RpcGrainReferenceRuntime.InvokeRpcAsync`
(`RpcGrainReferenceRuntime.cs:92-96`) sends only `GrainId` + `InterfaceType` and ignores
`options`/version. It becomes a real bug the moment version or `Unordered` goes on the wire. The
client path is correct (`RpcGrainReferenceActivatorProvider.cs:154,202` call
`_versionProvider.GetLocalVersion`), so this is an asymmetry between the two halves.

### F6 — MEDIUM · Server: a missing proxy yields a wrong-typed reference instead of a clear error

`RpcServerGrainReferences.cs:99-106`: when `_proxyProvider.TryGet` fails for a non-default
interface, `TryGet` still returns a `PlainReferenceActivator` producing an `RpcServerGrainReference`
— which does not implement the requested interface. Server-side `GetGrain<IFooRpcGrain>(k)` where
the proxy is absent from `TypeManifestOptions.InterfaceProxies` (codegen not run on that assembly)
therefore fails with `InvalidCastException` inside `RpcGrainFactory.GetGrain<T>`
(`src/Rpc/Orleans.Rpc.Server/RpcGrainFactory.cs:33`) instead of Orleans' actionable
`InvalidOperationException: Unable to find an IGrainReferenceActivatorProvider…`. A codegen
misconfiguration becomes a cast error at the call site.

### F7 — LOW · `DeleteObjectReference` silently no-ops while `CreateObjectReference` throws

`src/Rpc/Orleans.Rpc.Client/RpcGrainFactory.cs:61-68` (identical in the server's copy).
`CreateObjectReference` throws `NotSupportedException("Grain observers are not supported in RPC
mode")`; `DeleteObjectReference` returns silently. `design.md` D-1 says both should be
`NotSupportedException`. Code that "cleans up" an observer gets no signal that observers were
never supported.

### F8 — LOW · `design.md` describes behavior the code does not implement

Two places where a reader trusting the design doc would be misled:

- **D-4** says the server runtime *"dispatches through the server's local `RpcCatalog` activation
  path (same-process invoke)"* and then, two sentences later, that it throws `NotSupportedException`.
  The code does the latter (`RpcServerGrainReferences.cs:42-49,62-65`). The first clause promises
  server-side grain-to-grain calls that do not exist and should be struck.
- **D-5** (and the proposal) says `Cast` of a non-RPC interface *"throws `NotSupportedException`
  naming the interface and pointing at the Orleans client."* It does not:
  `RpcGrainReferenceRuntime.Cast` (`RpcGrainReferenceRuntime.cs:99-113`) delegates to the
  reference activator, which throws Orleans' generic
  `InvalidOperationException: Unable to find an IGrainReferenceActivatorProvider for grain type …`.
  (This is the same throw as F1, and the same missing diagnostic.)

### F9 — LOW · `MigrationContext.SerializationHooks` — the same lazy-codec class of miss as F2

Deleted from the client (D-8: *"internal | no | delete"*). `src/Orleans.Core/Lifecycle/MigrationContext.cs:13`
carries `[SerializationCallbacks(typeof(SerializationHooks))]`, so its generated codec takes
`SerializationHooks` as a constructor argument and fails the same way:

```
FAIL MigrationContext -> InvalidOperationException: Unable to resolve service for type
     'Orleans.Runtime.MigrationContext+SerializationHooks' while attempting to activate
     'OrleansCodeGen.Orleans.Runtime.Codec_MigrationContext'.
```

Rated Low only because RPC has no dehydration/rehydration path and the RPC *server* never
registered it even pre-commit. It matters as corroboration that the audit's "consumed by RPC? no"
test was applied without modelling `CodecProvider`'s `ActivatorUtilities` path. Sweeping that
path properly: the `[RegisterSerializer]`/`[SerializationCallbacks]` types in
Orleans.Core/Core.Abstractions/Runtime are `GrainCancellationTokenCodec` (F2), `MigrationContext`
(this), `GrainReferenceCodec` (needs `IGrainFactory` — still registered), `IdSpanCodec`,
`SiloAddressCodec`, `GrainReferenceCopier` (no deps). So F2 + F9 are the complete set.

### F10 — LOW · Commit-message claim about `Orleans.sln` is inaccurate

The commit says *"Orleans.sln still builds under SDK 10 (its one NU1902 playground failure
reproduces on the clean tree)."* In fact `Orleans.sln` **fails**, on two projects
(`src/Orleans.Serialization.MessagePack` and `test/Benchmarks`), with 22 `NU1902`/`NU1903`
MessagePack vulnerability-audit errors under `TreatWarningsAsErrors=true` — not one, not a
"playground". The substantive point is sound and I verified it: there are **zero compile errors**,
and the NU failures reproduce at the pre-change commit `404b33974` under SDK 8.0.422, so the fork
exit did not break `Orleans.sln`. But "still builds" is not true, and `Orleans.sln` building is a
stated goal in `CLAUDE.md`.

### F11 — LOW · `MultiServerManifestProvider.Updates` is dead code that hangs if anyone enumerates it

`MultiServerManifestProvider.cs:109-119`: `Updates` now returns a fresh iterator per access that
yields the current manifest and then `await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)`.
This is behavior-faithful to the deleted `AsyncEnumerable<T>` (which was configured to never accept
updates), and **nothing consumes `IClusterManifestProvider.Updates`** in `src/Rpc` or in any
Orleans type RPC still registers (its only Orleans consumer was `GrainVersionManifest`, now
deleted). So it is currently dead. But a consumer that ever does `await foreach (var m in provider.Updates)`
*without* a cancellation token will hang forever rather than complete.

---

## Verified parity — explicitly *not* findings

Recorded so the list above is not padded and so a future reviewer does not re-litigate these.

1. **Grain-id addressing is byte-for-byte identical.** `RpcGrainFactory` (client and server) vs
   Orleans' internal `GrainFactory` (`src/Orleans.Core/Core/GrainFactory.cs`): all five key shapes
   use the same `GrainIdKeyExtensions.CreateGuidKey`/`CreateIntegerKey`/`IdSpan.Create` calls and
   the same `GetGrainInterfaceType` → `GetGrainType(…[, prefix])` → `GrainId.Create(grainType, grainKey)`
   → `CreateReference(grainId, grainInterfaceType)` sequence, with the same
   `string.IsNullOrWhiteSpace(grainClassNamePrefix)` branch. The keyed `"rpc"` resolver is
   correctly injected, so grain-type resolution reads the RPC manifest. Dropping Orleans'
   per-system-target cache is correct (RPC has no system targets). **No wire-addressing drift.**
2. **`RpcProxyProvider` / `RpcServerProxyProvider` are faithful copies of Orleans' internal
   `RpcProvider`** (`src/Orleans.Core/GrainReferences/GrainReferenceActivator.cs:179-275`): same
   `IAddressable` filter, same open-generic-definition indexing, same `GetMainInterface`
   most-derived selection, same `GenericGrainInterfaceType.TryParse` → `GetGenericGrainType()` →
   `MakeGenericType(GetArguments(typeConverter))` lookup. Only delta is an extra `null` guard. No
   case dropped.
3. **No manifest property key is missing.** `RpcManifestProvider` mirrors `SiloManifestProvider`
   (including the duplicate-key `InvalidOperationException`). The six provider registrations at
   `DefaultRpcServerServices.cs:126-131` cover all six Orleans registers at
   `DefaultSiloServices.cs:292-297`. `RpcTypeNameGrainPropertiesProvider` emits the same
   `type-name` / `full-type-name` / `diag.type` / `diag.asm` keys — and
   `grainClass.Assembly.GetName().Name` is *exactly* what Orleans' `CachedTypeResolver.GetName`
   returns (`src/Orleans.Serialization/TypeSystem/CachedTypeResolver.cs:19`), so `diag.asm` does not
   drift. `RpcImplementedInterfaceProvider` emits `interface.N` with a verbatim copy of
   `IsGrainInterface` and identical open-generic collapsing. `RpcGrainTypeOptionsProvider` /
   `RpcClientGrainTypeOptionsProvider` match `DefaultGrainTypeOptionsProvider` rule-for-rule
   (including `IsImplementationType`). The `[Version]` stamping the fork had commented out is now
   present — a genuine improvement.
4. **`RpcInterfaceVersionProvider` matches `GrainVersionManifest.GetLocalVersion`.** Present-but-
   missing/unparseable `version` → `0` (Orleans reaches the same result via `BuildLocalVersionMap`'s
   `version = 0` default); absent → generic-mapping cache → `TryParse … IsConstructed` → recurse on
   the unconstructed id → else `0`. Reading `LocalGrainManifest` live per call instead of
   snapshotting in the constructor is a **deliberate and strictly safer** deviation for RPC (the
   client's manifest is empty until the server handshake lands; Orleans' constructor-time snapshot
   would have frozen every version at 0).
5. **The handshake contract hash is unaffected by the new `version` property** — `RpcServer` hashes
   the interface `Type` via `RpcInterfaceContractHasher.ComputeHash`, not the manifest property bag.
   No cross-version handshake skew from D-6.
6. **`RpcInterfaceMethodMap`** (replacing `InterfaceToImplementationMappingCache`) builds a
   superset of Orleans' map (it also walks base interfaces via `GetInterfaceMap`), which is safe.
7. **The rest of the DI audit is sound.** Every other deleted registration — options formatters,
   environment statistics, `MessageFactory`, `MessagingTrace`, `ClientProviderRuntime`,
   `ClientGrainContext`, `IRuntimeClient`/`IInternalClusterClient`/`IInternalGrainFactory`,
   `InterfaceToImplementationMappingCache`, `ITimerRegistry`/`IAsyncTimerFactory`, placement
   resolvers, `GrainCountStatistics`, `GrainBindingsResolver`, `CancellationSourcesExtension`, the
   dead `TypeManagementOptions`/`ClientMessagingOptions` config blocks, and the client-side
   properties/type providers — has **no** remaining resolution site in `src/Rpc`, `test/Rpc`,
   `granville/samples`, or in any Orleans type RPC still registers. The constructors of every
   Orleans *public* type RPC registers (`GrainReferenceActivator`, `GrainPropertiesResolver`,
   `GrainInterfaceTypeResolver`, `GrainTypeResolver`, `GrainInterfaceTypeToGrainTypeResolver`,
   `OrleansJsonSerializer` + its lazy `TypeResolver`/`GrainReferenceActivator` resolution) all
   resolve against the post-deletion container. No `IConfigureOptions<TypeManifestOptions>` was
   deleted. The `TimerRegistry` deletion is safe as documented: Orleans' only lazy consumer is
   `AsyncEnumerableGrainExtension` (`_grainContext.GetComponent<ITimerRegistry>()`), which is
   registered solely by `DefaultSiloServices` and never by RPC, and `SimpleRpcGrainContext.Scheduler`
   already threw, so grain timers were already dead. The leak is one level deeper than the audit
   looked — in `CodecProvider`'s `ActivatorUtilities` path (F2, F9).

---

## Recommended disposition

- **Must close before "done":** F1, F2, F3.
  - F1: either register a permissive fallback activator provider for standalone RPC hosts (no
    Orleans client in the container), or make the naming contract explicit — document it, validate
    it at startup, and throw an error that *names the rule*. The current state is a hard,
    undocumented, fatal constraint on every consumer, and the suite cannot see it.
  - F2: decide and implement one of — (a) add `IGrainCancellationTokenRuntime` to the
    `OrleansInternals` remainder (accessor or `DispatchProxy`; note it is `internal`), or (b)
    register a codec that throws a *clear* "GrainCancellationToken is not supported over Granville
    RPC — use CancellationToken" error, and move it to the BREAKING list. Either way, correct the
    D-8 row and the proposal's unsupported "was never supported" assertion.
  - F3: give the two flavors distinct package identity before WP-K.
- **Should close:** F4 (or explicitly defer to ROADMAP 2.4 keyed-only DI, with the ordering hazard
  written down), F5, F6.
- **Doc-only:** F7, F8, F10.
- **Note and move on:** F9, F11.

The spike's own warning was right, and this review confirms it precisely: *"the P1 work … is
behavior-changing, and unlike the accessor layer it is entirely unprobed."* The accessor layer —
the 20% that was in doubt — is solid. The 80% that carried the schedule risk is where all three
High findings landed, and all three are in the *seams* (deleted fallbacks, lazily-activated
codecs, package identity), not in the reimplemented classes themselves.
