# Building Granville RPC

Granville RPC consumes stock `Microsoft.Orleans.*` packages. The Orleans assembly-renaming,
type-forwarding shim, assembly-redirect, and nuspec-rewrite pipelines were retired by WP3.3.

## Prerequisites

- .NET 10 SDK (the version policy is in `global.json`)
- PowerShell 7 (`pwsh`)
- Git

## Canonical commands

Run commands from the repository root.

```powershell
# Build RPC source and supported RPC tests
./granville/scripts/build.ps1

# Also pack the current RPC projects, then build HelloRpc and Shooter against that local feed
./granville/scripts/build.ps1 -Samples

# Verify the upstream Orleans solution without Granville assembly renaming
./granville/scripts/build.ps1 -UpstreamOrleans -SkipTests

# Produce and validate Granville.Rpc.* packages in Artifacts/Release
./granville/scripts/pack.ps1

# Clean RPC and sample bin/obj output; add -Artifacts to remove the local feed
./granville/scripts/clean.ps1 -Force

# Increment the fourth version component
./granville/scripts/bump-version.ps1

# Validate or advance the stock Orleans dependency line
./granville/scripts/sync-upstream.ps1 -OrleansVersion 10.2.1 -GranvilleRevision 2 -VerifyOnly
```

`bootstrap.ps1` is the front-door proof from WP3.1–3.2. It cleans the relevant build output and
local feed, packs the RPC graph, builds HelloRpc against the new feed, and runs its server/client
exchange:

```powershell
./granville/scripts/bootstrap.ps1
```

## Build configurations

Build selection is explicit through script parameters; build files are never swapped:

| Selection | Command |
|---|---|
| RPC + tests | `build.ps1` |
| RPC only | `build.ps1 -SkipTests` |
| RPC packages + samples | `build.ps1 -Samples` |
| Upstream Orleans verification | `build.ps1 -UpstreamOrleans -SkipTests` |
| Packages | `pack.ps1` |

The root `Directory.Build.targets` is restored to the upstream Orleans version. The former
`.original`, `.compatibility`, and `.pack` variants are historical records under
`granville/historical/build-target-variants/`; there is no supported fork/compatibility profile.
The upstream compile check disables NuGet audit because inherited Orleans dependencies currently
trigger advisory-as-error restore failures; dependency auditing remains a separate maintenance gate.

## Packaging invariants

`pack.ps1` uses ordinary MSBuild/NuGet pack properties. It performs no generated-nuspec editing and
fails if a package contains:

- a `-stock` or `-granville-shim` suffix;
- a `Granville.Orleans.*` dependency; or
- a library asset outside `lib/net10.0`.

Samples use the exact generated `10.2.1.2` Granville RPC version and official Orleans 10.2.1 packages. The
repository-local feed is `Artifacts/Release`; `build.ps1 -Samples` regenerates it from the RPC
projects built by that invocation before restoring the samples.

## Historical tooling

The old scripts, compatibility tools, type-forwarding source, and target variants are retained
under `granville/scripts/historical/` and `granville/historical/`. The committed generator `.exe`
was deleted. Its historical driver invokes `dotnet run --project`, so the generator is built from
source if the retired pipeline is examined.
