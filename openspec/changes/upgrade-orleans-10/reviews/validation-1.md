Fix commits: cb9b99022..cdd862e44

# Validation 1 — Orleans 10 upgrade fast triage

Date: 2026-07-12
Branch: `orleans-10-upgrade`
Pin exercised: stock `Microsoft.Orleans.*` 10.2.1

## Fix-pass dispositions (2026-07-13)

- **H1 — fixed.** Independently reproduced before editing: the report's direct server command
  exited 134 with the stated `SimpleRpcGrainContext.GetTarget` `TypeLoadException`. All four
  `Granville.Rpc.IntegrationTest*` projects referenced the fork-source `src/Orleans.Sdk` while
  loading RPC assemblies compiled against stock Orleans 10.2.1. They now use the same conditional
  stock/fork SDK package references as the passing RPC test graph. `test-rpc.ps1` is now a
  fail-fast gate: it builds the harness, selects an available UDP port, waits for server readiness,
  propagates server/client failures, and always cleans up its background job. The client executable
  now returns nonzero on a failed RPC call. The post-fix client/server run completed `SayHello`,
  `Echo`, and `GetDetailedGreeting` successfully.
- **M1 — fixed for the supported test graph; legacy utilities deferred to WP3.3.** Independently
  confirmed that the sync routine selected only the two `*.Tests.csproj` files. A baseline build of
  every `test/Rpc` project also confirmed three pre-existing, non-test `Forkleans.*` diagnostics are
  already broken (`DebugTest` and `SimpleTest` use stale namespaces; `DiagnosticTest` has no entry
  point). The routine now discovers every project, explicitly excludes only those three legacy
  manual utilities, builds and package-audits all eight supported projects, runs both xUnit suites,
  and runs the executable integration harness. The exclusion and reason are documented in the
  checklist; removal or modernization of the three utilities is tracked in ROADMAP WP3.3.
- **L1 — fixed.** ROADMAP WP2.2 and the implementation-stage status now record the current
  **194 passed / 1 skipped** RPC result plus Security **12/12** and the passing executable harness.
  ROADMAP WP2.3 now records the expanded eight-project test graph and **119** exact Orleans asset
  entries instead of the earlier 74-entry subset.

## Verdict

The scoped stock-package RPC gates are green, and the accessor canary is green. The
upgrade is not fully clean because the legacy executable integration harness under
`test/Rpc/` cannot start, and the sync routine does not cover that harness. The
serialization spot-check found public API usage and no suppression or copied Orleans
implementation, but no ArcBuffer-specific migration is present; the code appears to
avoid that API through the public `IBufferWriter<byte>` serializer overload.

## Findings ranked by severity

### HIGH — H1: the documented `test/Rpc` integration harness fails at runtime

`pwsh test-rpc.ps1` successfully builds its initial projects, starts the client phase,
then the server cannot start. A direct reproduction is:

```text
cd test/Rpc
dotnet run --project Orleans.Rpc.IntegrationTest.Server/Orleans.Rpc.IntegrationTest.Server.csproj --no-build
```

The process exits with code 134 and reports:

```text
System.TypeLoadException: Method 'GetTarget' in type
'Granville.Rpc.SimpleRpcGrainContext' from assembly 'Granville.Rpc.Server,
Version=10.0.0.0' does not have an implementation.
```

The failure occurs while constructing `RpcCatalog`, before the server listens. The
integration server/client/combined projects all directly reference
`src/Orleans.Sdk/Orleans.Sdk.csproj`, unlike the passing stock RPC test graph. This
mixes the forked source Orleans assembly shape with the stock-Orleans-built RPC
assembly, so the integration harness is neither a successful full-suite gate nor a
valid end-to-end run against the pinned stock package graph. No fix was made.

### MEDIUM — M1: the release-sync routine does not cover all `test/Rpc` projects

`granville/scripts/sync-upstream.ps1` discovers only `*.Tests.csproj` under
`test/Rpc/`. Its successful run therefore covered the two xUnit projects, not the
four executable integration projects (or the other executable diagnostic/simple
projects). The checklist accurately describes this narrower selection as “every
`*.Tests.csproj`”, but the OpenSpec/request wording says to validate the full
`test/Rpc/` suite. The uncovered integration server is the one which fails at runtime
above. The script's exact-package audit likewise only inspects the projects it built.

### LOW — L1: verification counts in completion documentation are stale

The current implementation status in `granville/docs/AI-PROMPTS-2026-07.md` and the
Orleans 10 row in `granville/ROADMAP.md` say RPC is 160 passed / 1 skipped. The current
branch run is 194 passed / 1 skipped in `Granville.Rpc.Tests`, plus 12/12 Security.
The discrepancy is explained by later observer tests/commits on this branch, but the
completion text does not describe the checkout actually validated. The sync checklist
and script behavior otherwise match the implemented stock-package workflow.

## Verification performed

### OpenSpec and branch

- Read `openspec/AGENTS.md` and all files under
  `openspec/changes/upgrade-orleans-10/`.
- Confirmed current branch: `orleans-10-upgrade`.
- `openspec validate upgrade-orleans-10 --strict` passed.
- No upstream remote was added; the only configured remote is `origin`.

### Build and package graph

Ran:

```text
pwsh granville/scripts/sync-upstream.ps1 -OrleansVersion 10.2.1 \
  -GranvilleRevision 1 -VerifyOnly -Configuration Release
```

All eight source-side projects discovered under `src/Rpc/` (including the session
isolation executable) and both `*.Tests.csproj` projects built successfully. Builds
had warnings but no errors; the largest warning sets were existing nullability
warnings in the client/server projects. The script reported 74 resolved
`Microsoft.Orleans.*` asset entries, all exactly 10.2.1.

### Runtime canary

The sync gate ran `granville/test/fork-exit-spike/` for `net10.0` against the exact
10.2.1 override. All 14 checks passed, including the `UnsafeAccessorType` paths,
reflection paths, DispatchProxy path, DI registration path, and the expected
closed-generic accessor `MissingMethodException` check. The process ended with
`All checks passed.`

### Tests

- `Orleans.Rpc.Security.Tests`: 12 passed, 0 skipped, 0 failed.
- `Granville.Rpc.Tests`: 194 passed, 1 skipped, 0 failed, 195 total. The sole skip is
  the documented Ruffles stress test.
- `src/Rpc/test/SessionIsolationTest.csproj`: cross-session serialization passed for
  normal, isolated, and fresh-session paths.
- `test/Rpc/test-rpc.ps1`: build phase passed, runtime phase failed as H1 describes.

### ArcBuffer/codec spot-check

`RpcMessageSerializer` uses Orleans' public `Serializer.Serialize`/
`Serializer.Deserialize` APIs with `ArrayBufferWriter<byte>`. The isolated-session
factory constructs public `SerializerSession` instances from public
`TypeCodec`/`WellKnownTypeCollection`/`CodecProvider` services and uses the public
serializer overloads. The custom codecs are small RPC-owned implementations: the
observer codec uses a generated surrogate, and the `GrainCancellationToken` codec
throws an explicit actionable `NotSupportedException` because RPC cannot provide
Orleans silo cancellation propagation.

There are no `ArcBuffer` references in `src/Rpc/` or `test/Rpc/`, no Orleans internal
implementation copied into the upgrade code, and no serialization-related
`NoWarn`/`#pragma warning disable` suppression. The Orleans 10 upgrade commit itself
contains no serializer/codec rewrite; the compatibility result is instead that the
existing public `IBufferWriter<byte>` path remains valid. The passing session-isolation
check and the 194-test suite provide runtime evidence for the exercised paths, but do
not constitute deep codec coverage.

### Sync routine and checklist

`granville/scripts/sync-upstream.ps1` exists with the required `#!/usr/bin/env pwsh`
shebang. Its help path works, `-VerifyOnly` did not edit the worktree, it refuses
`main`/`master`, runs the canary/build/package-audit/test gates, and stops before
commit/tag/push. `granville/docs/ORLEANS-RELEASE-SYNC-CHECKLIST.md` exists and
describes pin bump → version reset → canary → RPC build/tests → review/commit →
explicit tag, including the no-source-merge policy. Those two deliverables are
present and materially describe the implemented routine, subject to M1's narrower
test-project coverage.

## Overall outcome

The stock 10.2.1 RPC library/test graph and runtime accessor surface are healthy in
the scoped gates. The change is not fully validated for the repository's executable
`test/Rpc` integration harness: it is currently broken by a fork-source/stock-RPC
assembly-shape mismatch and is omitted from the sync routine's gates. The issue and
the stale verification counts should be resolved or explicitly accepted in a follow-up
before treating the OpenSpec change as completely production-ready.
