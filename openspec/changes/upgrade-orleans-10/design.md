## Context

WP2.1b removed Granville RPC's compile-time dependency on forked Orleans assemblies. `src/Rpc/` and
`test/Rpc/` now consume stock `Microsoft.Orleans.*` 9.1.2 packages, with only a small internal-member
surface reached through `OrleansInternals` and runtime unsafe-accessor bindings. The fork-exit probe
already showed that surface matching Orleans 10.2.1, but it must be rerun against the version that is
actually pinned.

This changes the release model completely: Orleans updates are NuGet dependency updates. Merging an
upstream tag would restore the maintenance burden which WP2.1b intentionally removed.

## Goals / Non-Goals

### Goals

- Pin all stock Orleans dependencies used by RPC and its tests to stable 10.2.1.
- Keep the RPC keyed-DI boundary (`"rpc"`) intact so it can coexist with an Orleans runtime.
- Adapt RPC serialization to Orleans 10 APIs with focused regression coverage.
- Verify unsafe-accessor bindings at runtime using the fork-exit canary.
- Establish a small, repeatable per-release dependency-sync command and checklist.
- Preserve all upstream Orleans source files unchanged.

### Non-Goals

- Merging, rebasing, or otherwise importing upstream Orleans source.
- Building or releasing forked Orleans/shim packages.
- Updating samples or unrelated dependencies.
- Tagging or merging the review branch.

## Decisions

### Decision 1: Stock-package upgrade only

**What**: Change the `Microsoft.Orleans.*` package pin from 9.1.2 to 10.2.1 in the RPC build graph.

**Why**: Fork exit made stock packages the source of truth. A source merge is both unnecessary and
architecturally incorrect.

**Guardrail**: Do not add an upstream remote or touch upstream Orleans implementation files. If an
upstream file proves unavoidable, document it in
`granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md` before committing.

### Decision 2: Version line follows the dependency line

**What**: Set `VersionPrefix` to `10.2.1` and reset `GranvilleRevision` to `1`.

**Why**: Granville package versions remain visibly aligned with their Orleans compatibility line,
while the fourth component identifies Granville releases.

### Decision 3: Serialization compatibility belongs in RPC

**What**: Adapt Granville RPC to Orleans 10's ArcBuffer and codec APIs, preserving message-isolated
serializer sessions and existing wire behavior where the public contract has not changed.

**Why**: This coupling exists even after fork exit because RPC deliberately reuses Orleans codegen
and serialization. Fixes belong in `src/Rpc/`, with tests under `test/Rpc/`.

**Failure boundary**: If serialization remains broken after two substantive implementation attempts,
stop and record the failing API/behavior, both attempted approaches, exact diagnostics, and the
smallest reproduction. Do not add reflection fallbacks, copied Orleans internals, or silent codecs.

### Decision 4: Runtime probe is a release gate

**What**: Restore/build/run `granville/test/fork-exit-spike/` against the same 10.2.1 pin before the
full RPC suite.

**Why**: Unsafe-accessor binding failures can compile cleanly and fail only when invoked. A runtime
probe is the appropriate canary.

### Decision 5: Sync command validates; humans tag

**What**: `granville/scripts/sync-upstream.ps1` automates the dependency-pin checks, probe canary,
and RPC suite. The checklist covers version reset, review, commit, and tag steps.

**Why**: The mechanical gates should be repeatable and fail-fast, while branch review and release
tag creation remain explicit human decisions.

## Risks / Trade-offs

- **Orleans serialization breaks**: resolve with direct API adaptation and focused tests; enforce the
  two-attempt failure boundary above.
- **Accessor drift hidden by compilation**: invoke every required binding in the probe canary.
- **Partial package upgrades**: make the sync script detect stale 9.1.2 pins in the scoped RPC graph.
- **Script drift**: accept an explicit target version and keep commands visible/documented rather
  than hiding them behind repository-wide fork tooling.

## Migration Plan

1. Reconcile and strictly validate this OpenSpec change.
2. Create/use `orleans-10-upgrade`; do not merge it to `main` during implementation.
3. Bump the scoped stock package references and Granville version line.
4. Build, adapt serialization APIs, and run focused tests.
5. Run the fork-exit probe canary against the exact pin, then the complete `test/Rpc/` suite.
6. Add and exercise the release-sync script/checklist.
7. Mark roadmap/OpenSpec/prompt completion, commit logical chunks, and leave the branch for review.

## Open Questions

None. The fork-exit architecture, target package line, failure boundary, and branch policy are fixed
by the approved implementation request.

