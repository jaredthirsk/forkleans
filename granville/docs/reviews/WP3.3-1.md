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

### Low — every package emits a missing-readme warning

`pack.ps1` successfully produced and validated all seven packages, but NuGet emitted its
missing-readme warning for every package. The current package archives contain no README
entry. The same warning and absence were present in the pre-consolidation packages, so this
is not a consolidation regression; it remains a production packaging-quality gap.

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

The consolidation preserves package payloads, assembly type inventories, and dependency
coverage, and the clean bootstrap proof is green. It does not satisfy the requested “every
canonical script succeeds from scratch” bar: sync requires a pre-created local feed and,
once that precondition is supplied, the reviewed RPC suite has one failed observer test.
The two High findings should be resolved or explicitly dispositioned before WP3.3 is treated
as fully production-ready. No implementation fixes were made in this review.
