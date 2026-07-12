Fix commits: 0f4bf7637..b1a23ed4b

# Validation 2 — round-2 adversarial review of the fork exit (WP-R / ROADMAP 2.1b)

**Change:** `exit-orleans-fork`
**Fix commits reviewed:** `6fa13e4b2..c5fe9a8df` (the `Fix commits:` line in `validation-1.md`
reads `6fa13e4b2..694e30331`; the docs commit `c5fe9a8df` that carries the dispositions and the
spec corrections lands after it and is in scope here)
**Reviewer:** automated adversarial pass, 2026-07-11
**Grounding docs:** `openspec/changes/exit-orleans-fork/{proposal,design,tasks}.md`,
`openspec/changes/exit-orleans-fork/specs/orleans-integration/spec.md`,
`openspec/changes/exit-orleans-fork/reviews/validation-1.md`, `granville/ROADMAP.md`,
`granville/docs/AI-PROMPTS-2026-07.md`

## Fix-pass disposition (2026-07-12)

Every finding was independently re-verified before any change, and none was disputed — all
four hold. G1's mechanism was re-proven from scratch rather than trusted: a fresh fork-flavor
pack of `Orleans.Rpc.Client` at a scratch version yields `lib/net10.0` **only** (with the
`Granville.Orleans.*` dependency closure), while the feed's `9.1.2.204` artifact still carries
`lib/net8.0` (built before the fork-exit commits) — so a regenerated feed is unrestorable by
the net9.0 Shooter exactly as the finding proved; the bump script's sample-pin rewrite
(`bump-granville-version.ps1`, `"../samples/Rpc/Directory.Packages.props"` in its update list)
and the packaging script's `Remove-Item "$OutputPath\Granville.Rpc.*.nupkg"` glob were
confirmed at source. G2's TFM claim was checked against all 8 `src/Rpc` csproj (the
`<TargetFramework>net10.0</TargetFramework>` is unconditional — both flavors are net10.0);
G3 and G4 were confirmed by reading the cited files (WP-K's and WP-P's Stage 1 prompts indeed
never mentioned their transferred obligations).

| Finding | Disposition |
|---|---|
| G1 (MEDIUM, documented build command destroys the Shooter build) | **Fixed — recommendation (b), the executable guard.** New `granville/scripts/check-sample-tfm.ps1` scans every `.csproj` under `granville/samples/` that references a `Granville.Rpc.*` package and fails if it targets below net10.0 (currently 11 offenders: the 6 Shooter projects + Shooter.Shared variants and 5 `research/` probes). Called fail-fast from `build-granville-rpc-packages.ps1` **before** the feed `Remove-Item`, and from `build-all-granville.ps1` as a preflight **before** the version bump mutates `Directory.Build.props`/the sample pins — verified: both entry points now exit 1 with a message naming the offenders, WP-K, and the failure mode, and `-BumpRevision` no longer changes a single file. `-SkipSampleTfmCheck` on both scripts is the conscious override. Option (b) over (a) deliberately: the sample repoint/TFM bump is WP-K's declared scope (proposal out-of-scope list), and bumping 10+ Aspire/Blazor sample projects to net10.0 unsoaked in the last automated round would trade a proven failure for an unproven one; the review itself endorsed (b) as sequencing-preserving. The TFM bump, revision bump, `-stock` drop, and guard retirement are now **in WP-K's prompt body** (see G4), so the obligation is executable at both ends. |
| G2 (LOW, F3 disposition / D-14 misstate the flavor difference) | **Fixed (docs).** Design D-14 corrected — both flavors are net10.0-only and differ *only* in Orleans dependency closure; the stale-artifact root cause is named in place so the model isn't re-inherited. The `src/Rpc/Directory.Build.props` comment corrected likewise (and now warns that the published `9.1.2.204` artifacts are pre-fork-exit net8.0). A bracketed correction was appended to validation-1's F3 row pointing here, since that row is the disposition history future rounds read. |
| G3 (LOW, stray "(per WP-B)" cross-reference) | **Fixed (docs).** `proposal.md`'s `GrainCancellationToken` BREAKING entry now reads "(per WP-P / ROADMAP P.1)". |
| G4 (LOW, deferrals tracked in ROADMAP but not in the executing prompts) | **Fixed (docs).** Following the F4/WP-I model the finding endorsed: **WP-K Stage 1** gained a "Fork-exit obligations transferred from WP-R" paragraph (sample TFM bump to net10.0, `GranvilleRevision` bump + feed regen/repin, `-stock` suffix drop per D-14, guard retirement); **WP-P Stage 1** gained a cancellation constraint naming `GrainCancellationToken`/design D-13/ROADMAP P.1 and the shared cancel-message shape; **WP-M Stage 1** gained a precondition that WP-K has repointed the Shooter first. `tasks.md` section 9 records this fix pass; the ROADMAP 2.1b ⚠️ note now names the guard as the enforcement. |
| Part 4 item 1 (comment at the F6 throw site — explicitly not a finding) | **Adopted.** Comment added in `RpcServerGrainReferences.cs` at the no-proxy throw documenting that throwing from `TryGet` is safe only while the provider is the sole member of the keyed `"rpc"` activator, and that a chained/unkeyed registration must return `false` instead. |

**Final gate re-run (2026-07-12), full `test/Rpc/` suite against stock
`Microsoft.Orleans.* 9.1.2` (default build): GREEN** — `Granville.Rpc.Tests` **134 passed /
0 failed / 1 skipped of 135** (the single skip is the pre-existing Ruffles stress test; both
known-flaky reconnection tests passed this run), `Orleans.Rpc.Security.Tests` **12/12**.
`openspec validate exit-orleans-fork --strict` passes after the doc edits.

## Verdict

**All eleven validation-1 dispositions verify.** Every "fixed" item is genuinely fixed in code
(not papered over), every "accepted/noted" item's reasoning holds, and every deferred item is
tracked in `granville/ROADMAP.md`. Both final gates are green:

- **Roslyn internal-access sweep against stock `Microsoft.Orleans.* 9.1.2`: PASS.** All 7
  `src/Rpc` projects compile with **0 errors**; the positive control still fires; `[UnsafeAccessor]`
  is still confined to the server's `OrleansInternals.cs`.
- **Full `test/Rpc/` suite against stock packages: GREEN.** `Granville.Rpc.Tests`
  **134 passed / 0 failed / 1 skipped of 135**; `Orleans.Rpc.Security.Tests` **12 / 12**. This run
  the two known-flaky reconnection tests both passed, so the suite is 100% green end-to-end.

The F1 fix in particular is stronger than the disposition claims: I verified there is **not a
single unkeyed resolution** of `IGrainFactory` / `GrainReferenceActivator` / `IGrainReferenceRuntime`
anywhere in `src/Rpc`, so the "coexistence via the keyed-DI boundary, never type names" claim is
structurally true, not merely asserted.

**One new finding, from the fresh sample-smoke probe: G1 (MEDIUM).** It is not a code defect and
not a regression of the fix pass — it is a *repo-state* defect that the fix pass's F3 disposition
actively obscures. `granville/scripts/build-all-granville.ps1 -BumpRevision` — the exact command
`CLAUDE.md` tells you to run — now destroys the Shooter sample build. Three doc-level
inaccuracies (G2–G4) follow from the same root cause. Details below.

Nothing here blocks the direction, and nothing re-opens a validation-1 finding.

---

## Part 1 — Disposition verification

| Finding | Claimed | Verified? | Evidence |
|---|---|---|---|
| F1 (HIGH, `"Rpc"`-name contract) | Fixed | **YES — and stronger than claimed** | The `interfaceTypeStr.Contains("Rpc", …)` heuristic is gone from `RpcGrainReferenceActivatorProvider.TryGet`; the provider now binds every pair. Both hosts build a keyed (`"rpc"`) `GrainReferenceActivator` holding exactly the RPC provider (`DefaultRpcClientServices.cs:88-95`, `DefaultRpcServerServices.cs:98-108`). **Independent check I added:** `grep` for `GetRequiredService<IGrainFactory>` / `GetRequiredService<GrainReferenceActivator>` / `GetRequiredService<IGrainReferenceRuntime>` across all of `src/Rpc` returns **zero hits** — RPC resolves these keyed (`OutsideRpcClient.cs:230`) or by concrete type (`RpcGrainRuntime.cs:34` → `RpcGrainFactory`; the two activators → `RpcGrainReferenceRuntime` / `RpcServerGrainReferenceRuntime`). So the keyed boundary is airtight, and `IGrainRuntime.GrainFactory` (what a grain sees) is the RPC factory even co-hosted. Test `PlainNamed_Interface_Binds_And_Dispatches_EndToEnd` passes end-to-end over a real transport. |
| F2 (HIGH, `GrainCancellationToken` DI failure) | Fixed, option (b) | **YES** | Verified the override is *deterministic*, not lucky: `CodecProvider.ConsumeMetadata` consumes `metadata.Serializers` into `_fieldCodecs` at `CodecProvider.cs:94` and `metadata.FieldCodecs` at `:95`, and `AddFromMetadata` does a last-write-wins `resultCollection[genericArgument] = type` (`:131`). `FieldCodecs` is consumed **after** `Serializers`, so the Granville codec always wins over Orleans' `[RegisterSerializer]` `GrainCancellationTokenCodec`. Both hosts register it (`DefaultRpcClientServices.cs:163-168`, `DefaultRpcServerServices.cs:172-177`). Test `GrainCancellationToken_Fails_With_Clear_Unsupported_Error` exercises the **real RPC client container** (`Serializer.SerializeToArray`) and gets `NotSupportedException` naming both `GrainCancellationToken` and `CancellationToken` — not the old DI error. Rationale for (b) over an accessor bridge holds (propagation needs `ICancellationSourcesExtension` silo messaging RPC lacks). |
| F3 (HIGH, package identity collision) | Fixed | **YES — and I verified further than the fix pass did** | The fix pass only packed `Orleans.Rpc.Abstractions`, a **leaf** with no sibling Granville deps, so it could not have caught a suffix-propagation bug. I packed `Orleans.Rpc.Client`, which *does* have one. Stock (default): `Granville.Rpc.Client.9.1.2.204-stock.nupkg`, `lib/net10.0`, deps `Microsoft.Orleans.Core 9.1.2` + `Microsoft.Orleans.Serialization 9.1.2`, and critically `<dependency id="Granville.Rpc.Abstractions" version="9.1.2.204-stock" />` — the suffix **does** propagate to siblings, so the stock package graph is self-consistent and cannot silently pull a fork-flavored Abstractions. Fork (`-p:UseGranvilleOrleans=true -p:BuildAsGranville=true`): `Granville.Rpc.Client.9.1.2.204.nupkg`, deps `Granville.Rpc.Abstractions 9.1.2.204` + the `Granville.Orleans.*` closure. Distinct identity confirmed; `Artifacts/Release` contains no `-stock` packages and the NuGet global cache has no `-stock` entries, so nothing is poisoned. **But see G1/G2** — the *TFM* half of this disposition is wrong. |
| F4 (MEDIUM, co-hosted DI hijack) | Fixed for cited vectors; residual deferred | **YES** | Neither `RpcServerGrainReferenceActivatorProvider` nor `RpcServerGrainReferenceRuntime` is registered unkeyed any more (`DefaultRpcServerServices.cs:94,98-108` — concrete + keyed `"rpc"` only), so an RPC-first registration order can no longer install a throwing `IGrainReferenceRuntime` or a greedy provider into an Orleans host's chain. Residual (unkeyed `GrainReferenceActivator`/`IGrainFactory` `TryAdd` aliases stay first-registration-wins) is written down verbatim in **design D-12** (`design.md:210-226`) and tracked by **ROADMAP 2.4** (`granville/ROADMAP.md:49`) with an executing prompt (**WP-I**, `AI-PROMPTS-2026-07.md:1331`). Deferral is real, not a hand-wave. |
| F5 (MEDIUM, version/`Unordered` dropped server-side) | Fixed | **YES** | `RpcServerGrainReferences.CreateShared` now stamps `interfaceVersion` from the new `RpcInterfaceVersionProvider` and `InvokeMethodOptions.Unordered` from `GrainPropertiesResolver.TryGetGrainProperties` + `WellKnownGrainTypeProperties.Unordered` — a faithful mirror of Orleans' `GrainReferenceActivatorProvider`, using `TryGet…` so unknown grain types yield `None` rather than throwing. Test `ServerSide_Reference_Carries_Manifest_Interface_Version` asserts `[Version(3)]` reaches `reference.InterfaceVersion`. The client-side `InvokeMethodOptions.None` asymmetry is correctly characterized as pre-existing fork behavior, and both remain wire-latent. |
| F6 (MEDIUM, wrong-typed reference on missing proxy) | Fixed | **YES** | `RpcServerGrainReferenceActivatorProvider.TryGet` now throws `InvalidOperationException` naming the interface, the grain type, and pointing at Orleans code generation when a non-default interface has no proxy; untyped (`interfaceType.IsDefault`) keeps `PlainReferenceActivator`. Test `ServerSide_Missing_Proxy_Fails_With_Actionable_Error` asserts the message contains the interface id and "proxy". |
| F7 (LOW, silent `DeleteObjectReference`) | Fixed | **YES** | Throws `NotSupportedException` in all three implementations; test `Observer_Apis_Throw_NotSupported_On_Both_Halves` covers client factory, server factory, and `RpcClusterClient`. |
| F8 (LOW, design.md vs code) | Fixed (docs) | **YES** | `RpcCatalog` has **zero** occurrences left in `design.md`/`proposal.md`/`tasks.md`/`spec.md` — the false D-4 clause is genuinely struck, not softened. D-5 (`design.md:96-99`) now describes the actual behavior (client: proxy or plain-reference fallback; server: the D-4 actionable error). |
| F9 (LOW, `MigrationContext.SerializationHooks`) | Accepted / noted | **YES — reasoning holds** | Not fixed, correctly. RPC has no dehydration/rehydration path and the RPC server never registered the hooks even pre-fork. The D-8 table (`design.md:148`) now records the lazy-codec caveat, so the audit method's blind spot is documented rather than silently re-inherited. |
| F10 (LOW, commit-message claim) | Recorded; not amendable | **YES** | Commit messages are immutable history; the accurate record now lives in the review + disposition. The substantive point (zero compile errors; the `NU1902`/`NU1903` MessagePack audit failures are pre-existing at `404b33974` and unrelated) was already verified in round 1 and I did not re-litigate it. |
| F11 (LOW, `Updates` iterator hangs) | Accepted / noted | **YES — reasoning holds** | Still dead code (no consumer of `IClusterManifestProvider.Updates` in `src/Rpc` or in any Orleans type RPC registers), behavior-faithful to the fork. WP-P's streaming rework owns the path. |

### Also verified in the disposition text itself

- **The D-8 `IGrainCancellationTokenRuntime` row is genuinely corrected** (`design.md:142`) — it now
  reads "**yes, lazily** … the original 'no' cell missed the lazy-codec path, validation-1 F2".
- **The proposal's false "never supported" assertion is gone** — the string does not appear in
  `proposal.md` any more, and is replaced with an accurate account (fork-era serialization worked
  but propagation never did, so it was "a silent trap, not a working feature", `proposal.md:78-82`).
- **`GrainCancellationToken` is on the BREAKING list** (`proposal.md:73-82`).
- **D-13** (`design.md:228-243`) and **D-14** (`design.md:245-252`) exist and say what the
  disposition says they say.

---

## Part 2 — Final gates

### (1) Roslyn internal-access sweep against stock `Microsoft.Orleans.* 9.1.2` — **PASS**

Method note: round 1 used a `CSharpCompilation` + `GetDiagnostics()` harness because the spike's
Appendix warns that `csc` stops before method-body binding when *declaration* errors exist. That
caveat does not bind here: a **successful** build emits IL, and emitting IL requires binding every
method body. A green `dotnet build --no-incremental` is therefore a complete accessibility proof,
and I used it, backed by a positive control.

| Project | C# errors | Inaccessible-member errors (CS0122/CS1061/CS0117) |
|---|---|---|
| `Orleans.Rpc.Abstractions` | 0 | 0 |
| `Orleans.Rpc.Sdk` | 0 | 0 |
| `Orleans.Rpc.Security` | 0 | 0 |
| `Orleans.Rpc.Client` | 0 | 0 |
| `Orleans.Rpc.Server` | 0 | 0 |
| `Orleans.Rpc.Transport.LiteNetLib` | 0 | 0 |
| `Orleans.Rpc.Transport.Ruffles` | 0 | 0 |

Supporting checks:

- **The references are genuinely stock.** Every project's `obj/project.assets.json` resolves
  `Microsoft.Orleans.{Core,Core.Abstractions,Serialization,Serialization.Abstractions,Sdk,CodeGenerator,Analyzers}/9.1.2`
  in `targets`, and **no** `Granville.Orleans.*` library appears in `libraries` or `targets`. (The
  10 `Granville.Orleans.*` string hits in each assets file are `project/frameworks/net10.0/centralPackageVersions`
  entries — *declared-but-unused* central versions from `Directory.Packages.props`, not resolved
  packages. I checked this explicitly so the grep count is not mistaken for a fork leak.)
  The only `Granville.*` entries in `libraries` are `Granville.Rpc.Abstractions` /
  `Granville.Rpc.Sdk` with `"type": "project"` pointing at the local `.csproj` — project
  references, not packages.
- **Positive control: the harness still detects internal access.** Adding one file touching
  `Orleans.Runtime.RuntimeContext.Current` to `Orleans.Rpc.Client` produces
  `error CS0122: 'RuntimeContext' is inaccessible due to its protection level`. So "0 errors" is a
  real signal. (Control file removed afterwards; tree is clean.)
- **Internal access is still confined to the shim.** `[UnsafeAccessor]` appears only in
  `src/Rpc/Orleans.Rpc.Server/Runtime/OrleansInternals.cs` (3 accessors: `SetExecutionContext`,
  `ResetExecutionContext`, `get_Current`). The fix commits added **no** new accessor and no new
  internal touch.
- **The `BindingFlags.NonPublic` sites are still benign.** `RpcGrainReferenceActivatorProvider.cs:123`
  and `RpcServerGrainReferences.cs:171` both `GetConstructor(…, new[] { typeof(GrainReferenceShared), typeof(IdSpan) })`
  on the **code-generated proxy type in the consumer's own assembly** — precisely what Orleans'
  own `GrainReferenceActivator` does — not over Orleans internals. (Minor correction to round 1,
  which said there were "two" `NonPublic` sites: there are three. The third,
  `RpcInterfaceContractHasher.cs:149`, reflects over the members of the *consumer's grain interface
  types* to compute the handshake contract hash. Also not Orleans internals. Not a defect.)

### (2) Full `test/Rpc/` suite against stock `Microsoft.Orleans.* 9.1.2` — **GREEN**

| Suite | Result |
|---|---|
| `Granville.Rpc.Tests` | **134 passed / 0 failed / 1 skipped — 135 total** (1 m 29 s) |
| `Orleans.Rpc.Security.Tests` | **12 passed / 0 failed — 12 total** |

- 135 total = the 129 baseline + the 6 new `ReferenceBindingTests`. No test disappeared.
- The single skip is the pre-existing `TransportStressTests.Ruffles_Many_Concurrent_Clients_…`.
- **This run the two known-flaky reconnection tests both passed**
  (`Exhausted_Attempts_Transition_To_Failed_And_Clean_Up`,
  `Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces`), so the suite is 0-failure. That
  is consistent with — and further corroborates — the recorded baseline that these two are
  environment-flaky rather than deterministic failures: they failed in the fix-pass gate and
  passed here on identical code.
- The 6 new `ReferenceBindingTests` are honest regression tests, not tautologies: they boot a real
  RPC server + client over LiteNetLib, and `TestApp.Contracts.IPlainNamedGrain` /
  `TestApp.Grains.PlainNamedGrain` deliberately contain no `"Rpc"` substring anywhere in their
  fully-qualified names — so the suite is no longer structurally blind to F1's class of bug. I
  confirmed the F1 test dispatches end-to-end (`Echo` → `"plain:hello"`), not just that binding
  succeeds.

---

## Part 3 — New findings from the fresh probes

### G1 — MEDIUM · The documented build command now destroys the Shooter sample build (proven)

**This is the "sample smoke path" the round-1 review under-covered, and the F3 disposition's
account of it is wrong.**

`CLAUDE.md` instructs: *"use `pwsh_win @granville/scripts/build-all-granville.ps1 -BumpRevision`
to build as needed."* Running that command today does the following:

1. **Step -1** `bump-granville-version.ps1` bumps `GranvilleRevision` 204 → 205 **and rewrites
   `granville/samples/Rpc/Directory.Packages.props`** (`bump-granville-version.ps1:143-148`
   explicitly includes `"../samples/Rpc/Directory.Packages.props"` in its update list), so all 7
   `Granville.Rpc.*` pins in the Shooter move to `9.1.2.205`.
2. **Step 3** `build-granville-rpc-packages.ps1` first **deletes** the existing feed packages
   (`Remove-Item "$OutputPath\Granville.Rpc.*.nupkg"`, line 19 — a glob, so *every* version goes,
   including the 204s), then packs the fork flavor into `Artifacts/Release`.
3. Because WP-R made `src/Rpc` **net10.0-only**, the fork flavor now packs **`lib/net10.0` only**
   — I verified this by packing `Orleans.Rpc.Client` with `-p:UseGranvilleOrleans=true`.
4. **Step 5** `build-shooter-sample.ps1` restores `GranvilleSamples.sln`. All **10** Shooter
   projects are `<TargetFramework>net9.0</TargetFramework>`.

**Proof of the failure mode.** I packed the fork flavor at a scratch version into an isolated feed
and restored it from a clean `net9.0` consumer (the Shooter's exact TFM):

```
error NU1202: Package Granville.Rpc.Client 9.1.2.999 is not compatible with net9.0
  (.NETCoreApp,Version=v9.0). Package Granville.Rpc.Client 9.1.2.999 supports:
  net10.0 (.NETCoreApp,Version=v10.0)
```

**Why the sample appears to work right now.** `Artifacts/Release/Granville.Rpc.Client.9.1.2.204.nupkg`
still carries `lib/net8.0/Granville.Rpc.Client.dll` — it is a **stale, pre-fork-exit artifact**
(mtime 2026-07-11 10:07; the fork-exit commits land at 17:30). The Shooter restores against that
stale package. The sample's green status is an accident of the feed not having been regenerated,
not a property of the tree.

**Is it "known"?** Partly — and this is the nuance that matters. The obligation *is* recorded, in
four places: `proposal.md:54-56` (out of scope, "its net9.0 TFM must be bumped when WP-K repoints
it"), `granville/ROADMAP.md:46` (a ⚠️ note), `AI-PROMPTS-2026-07.md:1078` (*"do NOT rebuild the
`9.1.2.204` feed packages until WP-K bumps the revision and the Shooter TFM"*), and `design.md:280`.
So this is **not an unknown regression**. But:

- The guardrail is **prose in a prompts file that says "do not run the build script"**, while
  `CLAUDE.md` — the file every agent and contributor actually reads — says to run exactly that
  script. Nothing in `build-all-granville.ps1`, `build-granville-rpc-packages.ps1`, or
  `bump-granville-version.ps1` enforces or even warns about it.
- **WP-K's own prompt** (`AI-PROMPTS-2026-07.md:1584-1610`) — the prompt that is supposed to
  discharge this obligation — says nothing about the Shooter TFM, net10.0, or the `-stock` suffix.
  It is scoped purely to script consolidation. An implementer executing WP-K from its prompt would
  not know to do either.
- This collides head-on with the repo's stated goal in `CLAUDE.md`: *"We should be able to adopt
  changes from upstream Orleans, run our fork maintenance scripts, and be at a production-ready
  state again."* Right now, running the fork maintenance scripts leaves the repo **not** buildable.

**Recommendation (cheap, and it can land inside this change):** make the constraint executable
rather than aspirational — either (a) bump the Shooter's 10 projects to `net10.0` now (the sample
consumes an RPC stack that is already net10.0-only, so nothing is lost), or (b) add a fail-fast
guard to `build-granville-rpc-packages.ps1` that refuses to pack the fork flavor while any project
under `granville/samples/` targets below `net10.0`, with a message pointing at WP-K. Option (b) is
one `if` and preserves WP-K's sequencing. Either way, add the TFM bump and the `-stock`-suffix drop
to **WP-K's prompt**, not just the ROADMAP note.

### G2 — LOW · The F3 disposition and design D-14 both misstate how the two flavors differ

The F3 disposition (`validation-1.md:23`) says the fork flavor is *"plain `9.1.2.204` with
`Granville.Orleans.*` deps, **unchanged for the Shooter pin**."* The dependency closure is
unchanged; the **asset is not** — it moved from `lib/net8.0` to `lib/net10.0`. "Unchanged for the
Shooter pin" is materially false: that is precisely the change that makes a regenerated `9.1.2.204`
un-restorable by the net9.0 sample (G1).

Design **D-14** (`design.md:249`) says *"The two flavors differ **in TFM** and in their entire
Orleans dependency closure."* Also false: all 8 `src/Rpc` `.csproj` declare an **unconditional**
`<TargetFramework>net10.0</TargetFramework>` — there is no `UseGranvilleOrleans` condition on the
TFM anywhere. **Both flavors are net10.0.** They differ *only* in the Orleans dependency closure.
The same wrong claim is repeated in the new comment in `src/Rpc/Directory.Build.props`
(*"the fork flavor (UseGranvilleOrleans=true, net8.0 + Granville.Orleans deps)"*).

**Root cause, worth naming so it is not repeated:** the round-1 F3 table compared the *already-published
stale artifact* in `Artifacts/Release` (net8.0, built before the fork exit) against a *fresh* stock
pack, and attributed the TFM difference to the **flavor** when it actually belongs to the **build
date**. The fix pass inherited that mistaken model, wrote it into D-14 and into
`Directory.Build.props`, and — because it only ever packed the fork flavor's *deps* to check F3 —
never noticed the fork flavor is net10.0 too. The `-stock` fix itself is correct and does what it
needs to do; only the stated rationale is wrong. This is exactly the reasoning error that hid G1.

### G3 — LOW · Stray cross-reference in the proposal's BREAKING entry

`proposal.md:73-82` ends the `GrainCancellationToken` BREAKING entry with *"(per WP-B)"*. WP-B is
ROADMAP 1.2 (`[RpcMethod(DeliveryMode)]`), unrelated. From context (and from D-13, which says the
decision is recorded "for WP-P's cancellation design") this should read **WP-P**.

### G4 — LOW · The deferrals are tracked in the ROADMAP but not in the prompts that will execute them

The prompt asked me to check that deferred items are "actually tracked". They are — at the ROADMAP
level. But the tracking does not reach the artifact an implementer actually runs:

| Deferred item | Tracked in | **Missing from** |
|---|---|---|
| F4 residual (unkeyed `TryAdd` ordering hazard) | design D-12; ROADMAP 2.4; **WP-I prompt** | — (this one is fine) |
| F2 / D-13 (`GrainCancellationToken` decision) | design D-13; ROADMAP P.1 backlog (added by `c290a55c9`) | **WP-P's prompt** never mentions `GrainCancellationToken` or D-13 |
| F3 / D-14 (drop the `-stock` suffix) | design D-14; ROADMAP 2.1b ⚠️ note | **WP-K's prompt** |
| Shooter net9.0 → net10.0 (G1) | proposal out-of-scope; ROADMAP 2.1b ⚠️; WP-R status line | **WP-K's prompt**; `tasks.md`; WP-M |

The F4 deferral is the model to copy: ROADMAP row **plus** a work-package prompt that names the
work. The other three rely on someone reading a ⚠️ note in `ROADMAP.md` at the right moment. Cheap
fix: add the three obligations to the WP-K and WP-P prompt bodies.

---

## Part 4 — Explicitly *not* findings

Recorded so a future reviewer does not re-litigate them.

1. **`RpcServerGrainReferenceActivatorProvider.TryGet` throws instead of returning `false`** when a
   typed interface has no proxy (the F6 fix). That would be a bug in a *chained* provider setup —
   it denies later providers their turn. It is safe here **only** because the provider is the sole
   member of the keyed `"rpc"` `GrainReferenceActivator` and is never registered unkeyed (F1/F4
   fix). The two facts are load-bearing on each other. Worth a comment at the throw site so a
   future edit that re-registers this provider in a chain does not silently break fallback, but it
   is correct as written.
2. **Granville.Orleans strings in `project.assets.json`.** Ten per file — all
   `centralPackageVersions` declarations, zero resolved. Not a fork leak. (Flagging because the
   naive `grep -c Granville.Orleans obj/project.assets.json` reads as an alarm and is not one.)
3. **`Granville.Rpc.Abstractions/9.1.2.204-stock` appearing in `Orleans.Rpc.Client`'s assets
   `libraries`.** `"type": "project"`, path `../Orleans.Rpc.Abstractions/…csproj`. It is a project
   reference whose key happens to carry the `-stock` `PackageVersion`; nothing is being consumed
   from a package. Not a defect.
4. **`-p:PackageVersion=…` still works in the stock flavor** despite `Directory.Build.props` setting
   `<PackageVersion>` unconditionally under `UseGranvilleOrleans != true` — MSBuild global
   properties (`-p:`) cannot be overridden by a project-file `<PropertyGroup>` assignment. No sharp
   edge here.
5. **The client's `InvokeMethodOptions.None`** (vs the server now stamping `Unordered`) is
   pre-existing fork behavior, correctly identified as such in the F5 disposition, and remains
   wire-latent (`RpcGrainReferenceRuntime.InvokeRpcAsync` sends only `GrainId` + `InterfaceType`).
6. **`Orleans.sln`'s `NU1902`/`NU1903` MessagePack audit failures** — pre-existing at `404b33974`,
   unrelated to the fork exit, correctly recorded in F10. Not re-verified this round; round 1's
   verification stands.

---

## Recommended disposition

- **Close before "done": G1.** Not because the fork exit is wrong, but because the repo is
  currently in a state where the primary documented build command fails, guarded only by a prose
  note telling people not to run it. Pick (a) bump the Shooter to net10.0 now, or (b) add the
  fail-fast guard to `build-granville-rpc-packages.ps1`. Either is small.
- **Doc-only, fix in the same commit:** G2 (correct D-14 + the `Directory.Build.props` comment —
  the flavors differ in Orleans dependency closure, **not** TFM), G3 (WP-B → WP-P), G4 (push the
  three obligations into the WP-K / WP-P prompt bodies).
- **Nothing to re-open:** all eleven validation-1 findings are correctly dispositioned.

The mechanism of the fork exit was proven real in round 1; the seams that round 1 found broken are
now genuinely closed, and the regression tests added are the right ones — they would have caught
F1, F2, F5, F6 and F7 had they existed. The one thing round 1 and the fix pass both missed is the
same thing: **they reasoned about package flavors from a stale artifact instead of from a fresh
pack.** That single error produced a wrong D-14, a wrong `Directory.Build.props` comment, a wrong
"unchanged for the Shooter pin" claim, and left a build script that deletes the sample's only
working dependency. The code is in good shape; the packaging story needs one more honest pass.
