# Orleans dependency release-sync checklist

Granville RPC consumes stock `Microsoft.Orleans.*` packages after the fork exit. An Orleans release
sync is a dependency update—never an upstream-source merge. Do not add an `upstream` remote or run
the legacy fork-merge scripts for this workflow.

## 1. Select the release

- Confirm the target is a stable Microsoft Orleans release on NuGet (not a preview).
- Create a review branch, for example `orleans-10.2.2-upgrade`.
- Read the release notes for public API, serialization/codec, and dependency-minimum changes.
- Use the same three-part version for the Granville `VersionPrefix`; reset `GranvilleRevision` to
  `1` for a new Orleans line.

## 2. Update and run all gates

From the repository root:

```powershell
pwsh granville/scripts/sync-upstream.ps1 `
  -OrleansVersion 10.2.1 `
  -GranvilleRevision 1
```

The command updates the single RPC pin in `granville/Granville.Rpc.Dependencies.props`, aligns the
root and RPC version properties, and then runs these fail-fast gates:

1. fork-exit runtime canary against the exact pin;
2. every project under `src/Rpc/` and every supported project under `test/Rpc/` builds;
3. every resolved scoped `Microsoft.Orleans.*` asset is exactly the requested version;
4. both `*.Tests.csproj` projects and the executable client/server integration harness pass.

The supported `test/Rpc/` graph excludes `Orleans.Rpc.DebugTest`,
`Orleans.Rpc.DiagnosticTest`, and `Orleans.Rpc.SimpleTest`. Those are pre-Granville manual
`Forkleans.*` diagnostics, not automated tests; they are already non-compiling because of stale
namespaces or a missing entry point and are tracked for removal or modernization in WP3.3.

If restore reports a higher Microsoft.Extensions lower bound, rerun with the matching stable line:

```powershell
pwsh granville/scripts/sync-upstream.ps1 `
  -OrleansVersion 10.2.1 `
  -GranvilleRevision 1 `
  -MicrosoftExtensionsVersion 10.0.5
```

Use `-VerifyOnly` to rerun the gates without editing version files. The script refuses to run on
`main`/`master` and never adds remotes, merges source, commits, tags, or pushes.

## 3. Handle compatibility breaks

- Adapt public Orleans API changes in `src/Rpc/`; keep RPC DI registrations keyed as `"rpc"`.
- Add focused tests for every behavior change, especially generated invokables, response codecs,
  streams, and polymorphic payloads.
- Do not copy internal Orleans implementations or add reflection/codec fallbacks to make failures
  disappear.
- If a serialization issue survives two substantive approaches, stop. Record the exact failing
  API/behavior, diagnostics, minimal reproduction, and both approaches before requesting review.
- Treat any canary binding failure as a release blocker: `OrleansInternals` failures can compile
  cleanly and fail only at runtime.

## 4. Review and commit

- Confirm `git remote -v` has no newly-added upstream remote and no Orleans source tag was merged.
- Confirm upstream Orleans files are unchanged except intentional Granville root build/version
  configuration. Document any unavoidable upstream-file edit in
  `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`.
- Update ROADMAP/OpenSpec/release notes with the exact pin and test counts.
- Commit logical chunks with conventional messages and leave the branch for review.

## 5. Tag after approval

Only after the branch is reviewed and integrated into the release branch:

```powershell
git tag -a v10.2.1.1 -m "Granville RPC 10.2.1.1"
git push origin v10.2.1.1
```

Tagging and pushing are deliberate maintainer actions; `sync-upstream.ps1` stops before them.
