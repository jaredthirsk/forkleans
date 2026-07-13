Fix commits: a01847808..1807a00bd

# WP3.3 Stage 2 — Validation round 1

Date: 2026-07-13

## Scope and method

Reviewed the D11 requirements in `granville/docs/CRITICAL-REVIEW-2026-07.md`, the fork-exit
recommendation and qualifications in `granville/docs/FORK-EXIT-SPIKE.md`, and the latest
commits touching the consolidation paths:

```
36cf0fe70 chore(scripts): keep prompt-chain orchestration out of the legacy archive
31851040b fix(build): make upstream verification reproducible
87cab2dcb docs: complete WP3.3 consolidation
e2bd0c3d2 build(samples): migrate RPC consumers to net10
039fd0be6 build: consolidate stock Orleans pipeline
```

The review was run in fresh worktrees, with the current commit at `36cf0fe70`. The
pre-consolidation comparison used `15a79b34f`, the immediately preceding baseline for the
consolidation commit `039fd0be6`. No implementation files were changed during this review.

The D11 canonical scripts documented in `granville/docs/BUILDING.md` are `build.ps1`,
`pack.ps1`, `clean.ps1`, `bump-version.ps1`, and `sync-upstream.ps1`. `bootstrap.ps1` was
run separately as the required end-to-end proof. Build's documented sample and upstream
verification modes were also exercised.

## Findings ranked by severity

### High — `sync-upstream.ps1 -VerifyOnly` cannot run from a fresh checkout

Reproduction in a clean named-branch worktree, before creating `Artifacts/Release`:

```
pwsh -NoProfile -File granville/scripts/sync-upstream.ps1 \
  -OrleansVersion 10.2.1 -GranvilleRevision 2 -VerifyOnly
```

The command exited 1 in Gate 1 before the canary could run:

```
VerifyOnly: repository files will not be edited.
Gate 1/4: fork-exit runtime canary
error NU1301: The local source '/tmp/forkleans-wp33-sync/Artifacts/Release' doesn't exist.
```

`NuGet.config` unconditionally declares `./Artifacts/Release` as a package source, while
`sync-upstream.ps1` starts the canary at line 244 and does not create the directory or pack
the local feed first. Thus the canonical sync verification is not a from-scratch green
entry point, contrary to the Stage 2 requirement. Creating the feed manually by running
`pack.ps1` allowed the remaining gates to execute, but that is an additional undocumented
precondition for sync.

**Disposition: fixed (`a01847808`).** The exact command was independently reproduced in a fresh
named-branch worktree and failed with `NU1301` before Gate 1. `sync-upstream.ps1` now creates the
ignored local package-source directory before any restore; it does not pack or require local
Granville packages. From a second fresh named-branch worktree at `1807a00bd`, with no pre-existing
`Artifacts` directory, the exact command passed all four gates: canary, all builds, 119 exact
Orleans assets, Security 12/12, RPC 194 passed / 1 skipped, and the executable integration harness.

### High — the sync Gate 4 RPC suite has an observed observer failure

After the local feed was created, the same `sync-upstream.ps1 -VerifyOnly` run passed the
fork-exit canary, all RPC source/test builds, and exact Orleans package resolution
(`119 Microsoft.Orleans.* asset entries at 10.2.1`). Security tests passed 12/12. Gate 4
then failed one RPC test:

```
Failed Granville.Rpc.Tests.ObserverTests.Awaited_TaskOfT_Observer_Method_Returns_Its_Value
Awaited observer callback ... was rejected by the client:
Observer id ... no longer has a live local target.
Failed: 1, Passed: 193, Skipped: 1, Total: 195
```

The failing assertion is `test/Rpc/Orleans.Rpc.Tests/ObserverTests.cs:744`, and the failure
comes through `RpcServerGrainReferenceRuntime.InvokeTwoWayObserverAsync`. This means the
canonical dependency-sync verification is not green on the reviewed commit and exposes a
real awaited-observer behavior failure. A single run does not establish whether this is
deterministic or timing-sensitive, but it must be independently reproduced before WP3.3
can be considered fully verified. No fix was attempted.

**Disposition: fixed as a test-lifetime defect (`478bc4fdb`).** The finding is real but does not
require changing observer ownership. The implementation is intentionally weakly held, and
`src/Rpc/docs/OBSERVERS.md` requires the application to keep it alive. One independent full-suite
run and 20 focused fresh-process runs passed, confirming the failure is timing-sensitive. A
deterministic pre-fix diagnostic which created the observer outside the test's strong-root scope and
forced collection reproduced the exact `no longer has a live local target` rejection and server
stack. The test now uses `GC.KeepAlive(observer)` through the awaited assertion. The fresh
post-fix sync run passed the full RPC suite (194/1) with this test green.

### Medium — package metadata regressed during the packaging consolidation

The package payload and dependency graph were preserved, but the generated nuspec metadata
changed in a potentially undesirable way. For example, pre-consolidation
`Granville.Rpc.Sdk.10.2.1.1-stock.nupkg` contained:

```
<authors>Granville RPC Contributors</authors>
<projectUrl>https://github.com/jaredthirsk/orleans</projectUrl>
<description>- Granville RPC Fork with InternalsVisibleTo support</description>
```

The current `Granville.Rpc.Sdk.10.2.1.2.nupkg` contains:

```
<authors>Granville.Rpc.Sdk</authors>
<description>Orleans RPC SDK - attributes and interfaces for RPC-specific grain features</description>
```

and has no `projectUrl`. The component-specific descriptions are an improvement, but the
repository/project URL was lost and authors now default to the package ID rather than an
organization or contributor value. This affects all seven current packages and should be
made intentional before publishing.

**Disposition: fixed (`1807a00bd`).** The regression was independently confirmed in all seven
current nuspecs. `src/Rpc/Directory.Build.props` now explicitly supplies `Granville RPC
Contributors`, the actual `https://github.com/jaredthirsk/forkleans` project/repository URL, MIT
license metadata, and the package README. `pack.ps1` validates the authors and project URL in every
produced package so nearest-`Directory.Build.props` inheritance cannot silently regress them again.
Component-specific descriptions remain unchanged.

### Low — every package emits a missing-readme warning

`pack.ps1` successfully produced and validated all seven packages, but NuGet emitted its
missing-readme warning for every package. The current package archives contain no README
entry. The same warning and absence were present in the pre-consolidation packages, so this
is not a consolidation regression; it remains a production packaging-quality gap.

**Disposition: fixed (`1807a00bd`).** The absence was independently confirmed in all seven current
archives. A concise shared `PACKAGE-README.md` is now embedded as `README.md`, declared with
`PackageReadmeFile`, and enforced by `pack.ps1`. A fresh seven-package run emitted no missing-readme
warnings and validated the README entry in every archive.

### Informational — direct `build.ps1 -Samples` is cache-sensitive in the managed environment

The first clean-worktree invocation of `build.ps1 -Samples` failed during restore because the
default NuGet cache was read-only:

```
Read-only file system: '/home/jared/.nuget/packages/granville.rpc.server/10.2.1.2'
```

The command passed from the same clean source state after setting fresh writable
`NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH`, and `NUGET_PLUGINS_CACHE_PATH` directories. This
is an environment portability qualification rather than a source/build failure, and
`bootstrap.ps1` already isolates its caches. The standalone canonical build command does
not document or establish that isolation.

**Disposition: fixed (`a01847808`).** The exact cache failure was independently reproduced with the
default read-only `/home/jared/.nuget/packages`. When the caller has not selected
`NUGET_PACKAGES`, `build.ps1` now probes the default cache and falls back only when it is unwritable
to ignored `Artifacts/NuGetCache` package, HTTP, and plugin caches. The previously failing direct
`build.ps1 -Samples` command then passed every RPC/test project plus HelloRpc and the Shooter. The
script also creates the ignored local package-source directory for truly fresh checkouts.

## Canonical script and bootstrap results

| Entry point | Result | Evidence |
|---|---|---|
| `clean.ps1 -Scope All -Artifacts -Force` | PASS | Fresh worktree cleaned source outputs and local feed. |
| `build.ps1` | PASS | RPC source and supported tests built; compiler warning noise, no errors. |
| `build.ps1 -Samples` | PASS after writable-cache setup | HelloRpc and Shooter solutions built successfully; first attempt was blocked only by the read-only default NuGet cache described above. |
| `build.ps1 -UpstreamOrleans -SkipTests` | PASS | `Orleans.sln` built successfully; NuGet audit was disabled by the script as documented. |
| `pack.ps1` | PASS | Seven packages produced and package invariants validated. Missing-readme warnings emitted. |
| `bump-version.ps1` | PASS | Disposable worktree advanced `10.2.1.2` to `10.2.1.3`; no changes were copied back. |
| `sync-upstream.ps1 -VerifyOnly` | FAIL | Fresh run failed on the absent local feed; after packing, Gate 4 failed one awaited-observer test. |
| `bootstrap.ps1` | PASS | Fresh worktree cleaned, packed seven packages, built HelloRpc, completed live server/client exchange, and reported `[4/4] HelloRpc completed successfully.` |

The bootstrap client output included:

```
Hello, developer! (reliable)
Observer callback: pulse 1 (unreliable method)
```

## Package comparison against the pre-consolidation pipeline

The pre-consolidation script at `15a79b34f` was run with `-SkipSampleTfmCheck` in a fresh
worktree. It produced the same seven component IDs, with the old `10.2.1.1-stock` suffix:

```
Granville.Rpc.Sdk
Granville.Rpc.Abstractions
Granville.Rpc.Client
Granville.Rpc.Server
Granville.Rpc.Security
Granville.Rpc.Transport.LiteNetLib
Granville.Rpc.Transport.Ruffles
```

The consolidated pipeline produced the same seven IDs at `10.2.1.2`. Normalized archive
entry lists matched for every package; the only entry-list difference was NuGet's generated
core-properties UUID filename. Each package contains the expected `lib/net10.0/<component
DLL>` and packaging metadata, with no missing payload file detected.

IL type inventories from the pre- and post-consolidation component DLLs also matched for all
seven assemblies: no missing or added public/internal type was detected in the SDK,
Abstractions, Client, Server, Security, LiteNetLib, or Ruffles assembly inventories.

After normalizing package versions and repository commit metadata, nuspec dependency groups
matched. Current dependencies point to official Orleans `10.2.1` packages and current
Granville `10.2.1.2` packages; no `Granville.Orleans`, `-stock`, or `-granville-shim`
dependency was found. The metadata regression is limited to the authors/project URL change
described above, plus the pre-existing missing-readme warning.

## Historical dependency audit

The live top-level PowerShell scripts were searched for references to archived paths and
retired tool names. The only matches were these intentional guards or exclusions:

```
granville/scripts/pack.ps1:60  rejects -stock and -granville-shim package names
granville/scripts/pack.ps1:76  rejects retired dependency/suffix text in nuspecs
granville/scripts/build.ps1:41 excludes test/Rpc/historical from supported test discovery
granville/scripts/sync-upstream.ps1:16 documents historical diagnostics as unsupported
granville/scripts/sync-upstream.ps1:256 excludes test/Rpc/historical from supported test discovery
```

No live script invokes a script, generator, shim, target variant, or compatibility tool under
`historical/`. The prompt-chain orchestration scripts are live top-level workflow helpers,
not archived build dependencies. On this audit there is no silent runtime dependency on the
historical machinery.

## Overall disposition

The original validation established that consolidation preserved package payloads, assembly type
inventories, and dependency coverage while bootstrap stayed green. The fix pass independently
confirmed and closed all five findings: fresh sync no longer requires a pre-created feed, the
weak-observer lifetime test is explicitly rooted, package identity metadata and README are
enforced, and direct sample builds tolerate a read-only default NuGet cache. The primary fresh-sync
gate is now green (Security 12/12, RPC 194/1, integration harness passed).
