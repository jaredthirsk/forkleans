# Fork-exit spike probe

Research spike for [ROADMAP 2.1](../../ROADMAP.md) / [CRITICAL-REVIEW D10](../../docs/CRITICAL-REVIEW-2026-07.md):
can Granville RPC's Orleans-internal access be satisfied with `[UnsafeAccessor]` /
`[UnsafeAccessorType]` against **stock `Microsoft.Orleans.*` NuGet packages**, eliminating the fork?

Findings and the go/no-go recommendation live in
[granville/docs/FORK-EXIT-SPIKE.md](../../docs/FORK-EXIT-SPIKE.md).

This console app references the **official** Microsoft packages (not `Granville.Orleans.*`) and
exercises one representative of each internal-access pattern found in `src/Rpc/`. Exit code is the
number of failed checks.

## Running

The repo-root `global.json` pins SDK 8; this directory carries its own `global.json` selecting
SDK 10 (needed for `[UnsafeAccessorType]`), so run from this directory:

```bash
cd granville/test/fork-exit-spike
dotnet run -f net10.0            # full check set, using the shared stock-package pin
dotnet run -f net8.0             # net8-compatible subset (no UnsafeAccessorType)
dotnet run -f net10.0 -p:OrleansVersion=10.2.1 -p:MediVersion=10.0.5   # explicit-version check
```

The full net10.0 run passes against the shared Orleans 10.2.1 pin as of 2026-07-12.

This probe is also intended as a per-release canary once the exit lands: accessor/reflection
bindings break at *runtime*, not compile time, when Orleans internals drift, so run it against
each new stock Orleans release as part of the sync routine (ROADMAP 2.3).
