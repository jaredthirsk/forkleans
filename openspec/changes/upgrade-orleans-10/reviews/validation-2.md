# Validation 2 — Orleans 10 upgrade fresh verification

Date: 2026-07-13
Branch: `orleans-10-upgrade`
Pin exercised: stock `Microsoft.Orleans.*` 10.2.1
Fix range reviewed: `cb9b99022..cdd862e44`

## Verdict

All three original findings from validation-1 have dispositions which hold up.

- H1 is fixed: the stock-package integration harness now builds, starts, completes
  `SayHello`, `Echo`, and `GetDetailedGreeting`, and exits successfully.
- M1 is fixed for the supported automated `test/Rpc` graph. The three pre-existing
  legacy diagnostic utilities remain intentionally excluded, and their removal or
  modernization is explicitly tracked in WP3.3 with the same non-compiling reasons
  recorded by the fix pass.
- L1 is fixed: the ROADMAP and prompt-stage completion records contain the current
  194-pass/1-skip RPC result, Security 12/12 result, and 119-entry package-audit
  result.

The final stock-package gates are green: `src/Rpc/` builds with zero errors, the
supported `test/Rpc/` graph passes, the executable integration harness passes, the
probe canary passes all 14 checks, and OpenSpec strict validation passes. Builds still
emit existing nullable warnings, but no build or test gate failed. No new findings
were identified. The branch is ready for human review before merge.

## Original finding verification

### HIGH — H1: the documented `test/Rpc` integration harness fails at runtime

Disposition: fixed.

The fix range changes all four integration projects from the fork-source
`src/Orleans.Sdk` project reference to the conditional stock/fork SDK package graph.
The stock path uses `Microsoft.Orleans.Sdk` with `VersionOverride=$(GranvilleRpcOrleansVersion)`;
the fork path remains available behind `UseGranvilleOrleans=true`. The harness script
now builds the server and client, selects an available loopback UDP port, waits for a
server readiness message, propagates server/client failures, and cleans up its
background job in `finally`. The client returns a nonzero exit code when an RPC call
fails.

The final canonical run invoked:

```text
pwsh granville/scripts/sync-upstream.ps1 -OrleansVersion 10.2.1 \
  -GranvilleRevision 1 -VerifyOnly -Configuration Release
```

Its Gate 4 invocation ran:

```text
pwsh test/Rpc/test-rpc.ps1 -Configuration Release -NoBuild
```

The server started successfully and the client completed `SayHello`, `Echo`, and
`GetDetailedGreeting`, then reported `RPC integration harness passed.` The prior
`SimpleRpcGrainContext.GetTarget` `TypeLoadException` did not recur. The sync script
completed with `All Orleans dependency-sync gates passed for Granville 10.2.1.1.`

### MEDIUM — M1: the release-sync routine does not cover all `test/Rpc` projects

Disposition: fixed for the supported test graph; the three legacy utilities are
deferred and tracked.

The current `test/Rpc/` tree contains 11 project files. The sync routine discovers
all of them, excludes only these three named legacy utilities, builds the remaining
eight supported projects, audits their resolved Orleans packages, runs both xUnit
projects, and runs the executable integration harness:

```text
Orleans.Rpc.DebugTest       excluded — stale Forkleans namespaces
Orleans.Rpc.DiagnosticTest  excluded — no entry point
Orleans.Rpc.SimpleTest      excluded — stale Forkleans.Rpc namespaces
```

The checklist documents that these are pre-Granville manual diagnostics rather than
automated tests and tracks their removal or modernization in ROADMAP WP3.3. The
ROADMAP 2.3 entry records the eight-project supported graph and 119 exact Orleans
asset entries.

I independently rebuilt the three excluded projects. Their current failures match
the documented reasons:

- `DebugTest`: four `CS0246` errors for the missing `Forkleans` namespace.
- `DiagnosticTest`: `CS5001`, no static `Main` entry point.
- `SimpleTest`: two `CS0234` errors for missing `Forkleans.Rpc.TestGrainInterfaces`
  and `Forkleans.Rpc.Transport` namespaces.

Therefore the exclusion is explicit and bounded rather than an untracked omission.
There were no rejected dispositions in validation-1.

### LOW — L1: verification counts in completion documentation are stale

Disposition: fixed.

The Orleans 10 completion record in `granville/docs/AI-PROMPTS-2026-07.md` records
stock Orleans 10.2.1, RPC 194 passed with one documented skipped Ruffles stress test,
Security 12/12, the executable integration harness, and the scripted sync gates.
The ROADMAP 2.2 entry records RPC 194 passed / 1 skipped and Security 12 passed; the
ROADMAP 2.3 entry records the eight supported projects and 119 exact package assets.
These values match the final run below.

## Final verification gates

### OpenSpec and worktree

- Current branch: `orleans-10-upgrade`.
- `openspec validate upgrade-orleans-10 --strict`: passed.
- `git diff --check`: passed.
- The verify-only run did not edit repository files. The pre-existing unrelated
  worktree changes remain untouched.

### Probe canary

The sync routine's Gate 1 ran the `net10.0` fork-exit probe against the exact
10.2.1 override. All 14 accessor/reflection/DispatchProxy/DI checks passed, ending
with `All checks passed.`

### `src/Rpc/` and supported `test/Rpc/` build

The sync routine's Gate 2 rebuilt all eight source-side projects under `src/Rpc/`
(including `SessionIsolationTest`) and all eight supported `test/Rpc/` projects.
Every project reported `Build succeeded` with zero errors. Existing nullable
warnings were emitted by several projects; none were new gate failures.

Gate 3 verified 119 resolved `Microsoft.Orleans.*` asset entries, all exactly at
10.2.1.

### Tests

- `Orleans.Rpc.Security.Tests`: 12 passed, 0 skipped, 0 failed.
- `Granville.Rpc.Tests`: 194 passed, 1 skipped, 0 failed, 195 total. The single
  skip is the documented Ruffles stress test.
- Executable integration harness: passed, including all three RPC calls listed
  under H1.

## Overall outcome

The validation-1 dispositions are substantiated by the current code, documentation,
and final execution gates. No original finding remains open or unsupported. The
Orleans 10.2.1 upgrade branch is ready for human review before merge.
