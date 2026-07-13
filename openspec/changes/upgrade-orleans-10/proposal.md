# Change: Upgrade Granville RPC to Orleans 10.2.x packages

## Why

Granville RPC has exited the rebuilt Orleans fork and now builds against stock
`Microsoft.Orleans.*` NuGet packages. The next Orleans upgrade must therefore be a normal dependency
bump, not an upstream-source merge. Pinning the latest stable 10.2.x packages keeps RPC current while
the probe canary protects its small, runtime-bound `OrleansInternals` surface.

## What Changes

- **BREAKING**: bump the stock `Microsoft.Orleans.*` package references used by `src/Rpc/` and
  `test/Rpc/` from 9.1.2 to 10.2.1.
- Absorb Orleans 10 serialization API changes in Granville RPC, including ArcBuffer/codec changes,
  without modifying upstream Orleans source.
- Re-run the fork-exit probe canary against the exact pinned version so runtime-only
  `OrleansInternals` binding failures are caught.
- Update `VersionPrefix` to `10.2.1` and reset `GranvilleRevision` to `1`, producing the first
  `10.2.1.1` Granville build.
- Add a PowerShell release-sync command and checklist for the repeatable sequence: bump package pin,
  run probe canary, run RPC suite, then tag after review.
- Update the roadmap and execution-prompt status once all verification gates pass.

## Explicit Non-Goals

- Adding an `upstream` remote, fetching Orleans source tags, or merging/rebasing Orleans source.
- Updating forked `Granville.Orleans.*` assemblies, compatibility shims, Shooter, Aspire, ADO.NET,
  or the upstream Orleans solution.
- Merging the upgrade branch to `main` or creating a release tag during this change.
- Adopting unrelated Orleans 10 features.

## Impact

- Affected specs: `orleans-version` (new capability spec)
- Affected code:
  - `src/Rpc/**/*.csproj` and shared RPC dependency configuration
  - `test/Rpc/**/*.csproj` and shared RPC test dependency configuration
  - RPC serialization implementation and focused regression tests
  - `granville/test/fork-exit-spike/`
  - `Directory.Build.props`
  - `granville/scripts/sync-upstream.ps1`
  - Granville release-sync and roadmap documentation

