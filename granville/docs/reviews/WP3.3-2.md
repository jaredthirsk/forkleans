Fix commits: 31e7bbe3f..31e7bbe3f

# WP3.3 Stage 4 — Validation round 2

Date: 2026-07-13

## Scope and method

Read the annotated WP3.3 Stage 2 review, `granville/docs/reviews/WP3.3-1.md`, and
verified its recorded fix range:

```
Fix commits: a01847808..1807a00bd
```

The supplied repository worktree was not clean despite the prompt: it contained
pre-existing edits, deletions, and untracked files outside this review. I preserved
those changes and ran the verification in a clean detached worktree at `7220bd675`.
The package comparison used a separate clean worktree at the pre-consolidation
baseline `15a79b34f` and its `build-granville-rpc-packages.ps1 -SkipSampleTfmCheck`
pipeline.

The reviewed fix commits are:

```
a01847808 fix(build): make canonical verification self-contained
478bc4fdb fix(test): stabilize awaited observer lifetime
1807a00bd fix(pack): restore Granville package metadata
```

## Findings ranked by severity

### Medium — `build.ps1 -Samples` still fails from a fresh empty feed

Reproduction in the clean reviewed worktree, after:

```
pwsh -NoProfile -File granville/scripts/clean.ps1 -Scope All -Artifacts -Force
pwsh -NoProfile -File granville/scripts/build.ps1 -Samples
```

The RPC and test projects built successfully, but the first sample restore failed
with seven `NU1101` errors because `Granville.Rpc.Sdk`, `Granville.Rpc.Client`,
`Granville.Rpc.Server`, and `Granville.Rpc.Transport.LiteNetLib` were not present in
the newly-created `Artifacts/Release` source. `build.ps1` creates the local source
directory and handles the read-only NuGet cache, but it does not pack the Granville
packages before building samples.

This is separate from the fixed read-only-cache finding: the build log confirmed the
fallback to `Artifacts/NuGetCache`, and the same `build.ps1 -Samples` command passed
after `pack.ps1` populated the local feed. It is nevertheless a real fresh-checkout
failure of an advertised canonical entry point and is not covered by the Stage 3
disposition. No fix was attempted during this review.

**Disposition: fixed (`31e7bbe3f`).** `build.ps1 -Samples` now regenerates the local package
feed after building the RPC source and test projects, before restoring either package-referenced
sample solution. A new `pack.ps1 -NoBuild` path reuses those fresh binaries while retaining all
seven package-content validations; the build entry point passes `-NoRestore` as well, so the fix
does not duplicate compilation or restore work. The documented canonical command now states this
feed behavior explicitly.

The exact reproduction sequence above was rerun after removing all RPC, test, sample, and artifact
outputs. With the same read-only default cache fallback exercised, the single `build.ps1 -Samples`
invocation produced and validated all seven `Granville.Rpc.*` packages, then restored and built
both HelloRpc and the Shooter solution without a preparatory command. Post-fix verification also
passed the RPC suite (194 passed / 1 intentionally skipped), Security (12/12), the executable RPC
integration harness, and a clean `bootstrap.ps1` live reliable-call/observer exchange.

## Original finding dispositions

### High — fresh `sync-upstream.ps1 -VerifyOnly` local-feed failure

Disposition holds. On a fresh named-branch worktree, I removed `Artifacts/Release`
and ran the exact command:

```
pwsh -NoProfile -File granville/scripts/sync-upstream.ps1 \
  -OrleansVersion 10.2.1 -GranvilleRevision 2 -VerifyOnly
```

The script created the absent local package-source directory and passed all four
gates. The runtime canary passed, all RPC source/test projects built, exact Orleans
resolution verified the expected 119 `Microsoft.Orleans.*` asset entries at 10.2.1,
and Gate 4 passed Security 12/12 plus RPC 194 passed / 1 skipped of 195. The
executable RPC integration harness also passed. The original `NU1301` absent-feed
failure is fixed by `a01847808`.

### High — awaited observer callback failure

Disposition holds. The full fresh dependency-sync RPC suite passed with the awaited
observer test green, and the reviewed test contains the claimed `GC.KeepAlive(observer)`
root through the awaited assertion in `test/Rpc/Orleans.Rpc.Tests/ObserverTests.cs`.
The fix is limited to the test lifetime and does not weaken the documented weak-target
ownership contract. No observer implementation regression appeared in the full
194/1 RPC gate or in the integration harness.

### Medium — package authors/project URL metadata regression

Disposition holds. A fresh `pack.ps1` run produced all seven expected packages and
the script's new invariants passed for every archive. Each nuspec contains:

```
authors: Granville RPC Contributors
projectUrl: https://github.com/jaredthirsk/forkleans
```

The package dependency graph points to official `Microsoft.Orleans.*` 10.2.1
packages and current `Granville.Rpc.*` 10.2.1.2 packages. No `Granville.Orleans`,
`-stock`, or `-granville-shim` dependency or package suffix was found.

### Low — missing README in every package

Disposition holds. Every current package contains `README.md`, declares
`<readme>README.md</readme>`, and passed the pack-script check. The fresh packaging
run emitted no missing-readme warning.

### Informational — direct build cache sensitivity

Disposition holds for the original cache finding. A clean direct `build.ps1` run
with the default read-only `/home/jared/.nuget/packages` detected the unwritable
cache, selected ignored `Artifacts/NuGetCache`, created the absent local feed, and
built all supported RPC source and test projects successfully. The new Medium finding
above is a separate package-feed sequencing problem encountered only when the
optional samples are requested before packages have been packed.

## Canonical script and bootstrap results

| Entry point | Result | Evidence |
|---|---|---|
| `clean.ps1 -Scope All -Artifacts -Force` | PASS | Clean detached worktree removed RPC, test, sample, and feed outputs. |
| `build.ps1` | PASS | Supported RPC source and tests built from the empty-feed state; cache fallback was exercised. |
| `build.ps1 -Samples` | PASS after fix from empty feed | The command built RPC/test projects, produced and validated seven packages without rebuilding, then restored and built HelloRpc and Shooter. |
| `build.ps1 -UpstreamOrleans -SkipTests` | PASS | `Orleans.sln` built successfully with the documented audit override. |
| `pack.ps1` | PASS | Seven packages produced; metadata, README, retired-dependency, and net10.0 asset checks passed. Existing nullable compiler warnings remain, but no pack/readme warning occurred. |
| `bump-version.ps1` | PASS | Isolated worktree advanced 10.2.1.2 to 10.2.1.3 and updated the root/RPC/sample version pins. |
| `sync-upstream.ps1 -VerifyOnly` | PASS | Fresh named-branch run from no `Artifacts/Release`: canary, builds, 119 exact Orleans assets, Security 12/12, RPC 194/1, and integration harness passed. |
| `bootstrap.ps1` | PASS | Fresh clean/pack/build/live exchange completed with `[4/4] HelloRpc completed successfully.` Reliable call and observer callback both succeeded. |

## Package comparison against the pre-consolidation pipeline

The pre-consolidation baseline was repacked from `15a79b34f` with
`build-granville-rpc-packages.ps1 -SkipSampleTfmCheck`. Both pipelines produced the
same seven component IDs:

```
Granville.Rpc.Sdk
Granville.Rpc.Abstractions
Granville.Rpc.Client
Granville.Rpc.Server
Granville.Rpc.Security
Granville.Rpc.Transport.LiteNetLib
Granville.Rpc.Transport.Ruffles
```

The baseline packages were `10.2.1.1-stock`; current packages are `10.2.1.2`.
After normalizing the package version in the nuspec filename and the generated
core-properties UUID filename, the only entry-list difference for each package is
the expected new `README.md`. Every package still contains exactly one component DLL
under `lib/net10.0/` and no other library TFM.

ILSpy type inventories (classes, interfaces, structs, delegates, and enums) matched
for all seven component DLLs: no type was added or removed. The binary hashes are not
identical across the two independently-built pipelines, but the type inventory and
package payload shape are unchanged. Normalized nuspec dependency groups also match
apart from the expected Granville version transition, the new README/repository
metadata, and generated repository commit metadata.

## Historical dependency audit

The live top-level PowerShell scripts were searched for references to historical or
retired machinery. The only matches were intentional guards, exclusions, or
documentation:

```
granville/scripts/build.ps1:66   excludes test/Rpc/historical from supported test discovery
granville/scripts/build.ps1:89   documents the upstream NuGet-audit compatibility override
granville/scripts/pack.ps1:65   rejects -stock and -granville-shim package names
granville/scripts/pack.ps1:81   rejects retired dependency/suffix text in nuspecs
granville/scripts/sync-upstream.ps1:16  excludes historical diagnostic executables from supported tests
granville/scripts/sync-upstream.ps1:261 excludes test/Rpc/historical from supported test discovery
```

No live top-level script invokes a script, generator, shim, target variant, or
compatibility tool under `historical/`.

## Stage 6 — Final verification

Date: 2026-07-13

The Stage 5 range was verified as the single commit `31e7bbe3f` (`fix(build): populate
local feed for sample builds`). Its final-fix diff was inspected and is clean; it changes
only `granville/docs/BUILDING.md`, `granville/scripts/build.ps1`, and
`granville/scripts/pack.ps1`, with no upstream Orleans file changes.

Verification ran in the clean detached worktree `/tmp/forkleans-wp33-final-20260713`.
The canonical clean command passed, and `build.ps1` passed the full RPC source and
supported-test build from the empty-output state, including the read-only default NuGet
cache fallback. The required empty-feed `build.ps1 -Samples` run then failed before
packaging or sample restore while building `Orleans.Rpc.Server`:

```
MSB3101: Could not write state file .../obj\Release/net10.0/Orleans.Rpc.Server.csproj.AssemblyReference.cache
error: Could not find a part of the path .../obj/Release/net10.0/Orleans.Rpc.Server.GeneratedMSBuildEditorConfig.editorconfig
```

The command exited nonzero, so the automated loop was stopped as required. `pack.ps1`,
`build.ps1 -UpstreamOrleans -SkipTests`, the standalone `bump-version.ps1`,
`sync-upstream.ps1 -VerifyOnly`, and `bootstrap.ps1` were not run in this final
verification. Consequently, the Stage 5 dispositions are not closed by this round and
WP3.3 requires human follow-up; no fix was attempted.

## Overall disposition

All five original WP3.3-1 dispositions hold, and the one new Medium finding from this
round is fixed by `31e7bbe3f`. The exact adversarial empty-feed sequence is now green as
one `build.ps1 -Samples` invocation, with no lost package validation and no redundant
package compilation. RPC 194/1, Security 12/12, the executable integration harness, and
the clean bootstrap live exchange all pass after the fix. No upstream Orleans file was
changed. WP3.3 is ready for its final verification stage.
