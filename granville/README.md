<p align="center">
  <img src="assets/granville-rpc-logo.jpg" alt="Granville RPC logo" width="400px">
</p>

# Granville Orleans

Granville is a friendly fork of Microsoft Orleans which adds a separately named,
`Granville.Rpc.*` UDP RPC runtime. Granville RPC consumes the official
`Microsoft.Orleans.*` packages; it does not replace Orleans packages or present itself as an
official Microsoft distribution.

## Status

**The repository contains the WP3.4–3.5 package metadata and non-pushing publication tooling.** A
maintainer must inspect the packages and supply an API key before any nuget.org publication. The
current package line is Granville `10.2.1.2`, built against stock Orleans `10.2.1` and .NET 10.

Phase 1 delivered generated-invokable dispatch, per-method delivery modes, transport hardening,
same-endpoint reconnection, serial activation turns and lifecycle/idle collection, pull-based
async-enumerable calls, and observer callbacks. Phase 2 moved RPC onto public Orleans APIs wherever
possible, but current integration still includes the documented net10 `[UnsafeAccessorType]` bridge
and reflection-based construction of generated Orleans proxies on client and server. It pinned stock
Orleans 10.2.1 and added a repeatable upstream-release sync routine. The RPC and security suites, the
package-referenced HelloRpc sample, and the executable integration harness are the verification
contract for those outcomes.

This is still alpha software. Granville RPC is direct client/server UDP traffic, not an Orleans
cluster: it does not provide membership, placement, persistence, reminders, transactions, Orleans
streams, or Orleans server-to-server messaging. Its `[Reentrant]` and `[AlwaysInterleave]` calls
run genuinely concurrently, unlike Orleans' single-threaded interleaving behavior. Read
[Differences from Orleans](../src/Rpc/docs/Differences-from-Orleans.md) and
[the limitations guide](../src/Rpc/docs/LIMITATIONS.md) before production use.

## Repository map

| Piece | Location | Purpose |
|---|---|---|
| Granville RPC | [`/src/Rpc/`](../src/Rpc/) | `Granville.Rpc.*` packages and current user documentation |
| HelloRpc | [`samples/HelloRpc/`](samples/HelloRpc/) | Small front-door sample using published-shaped package references |
| Shooter | [`samples/Rpc/`](samples/Rpc/) | Advanced Blazor/Aspire multiplayer demonstration |
| Build and release scripts | [`scripts/`](scripts/) | Build, pack, bootstrap, sync, and non-pushing publication preparation |
| Documentation | [`docs/`](docs/) | Fork status, build instructions, reviews, and roadmap |
| Historical material | [`historical/`](historical/) and docs `historical/` folders | Retired fork/shim and implementation notes |

Upstream Orleans files are kept as untouched as practical. Any unavoidable upstream modification is
recorded in [MODIFICATIONS-TO-UPSTREAM.md](fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md).

## Quick start

Prerequisites: PowerShell 7 (`pwsh`) and the .NET 10 SDK. The front-door sample does not require
the .NET Aspire workload.

```powershell
pwsh granville/scripts/bootstrap.ps1
```

See [HelloRpc](samples/HelloRpc/README.md) for a reliable call, an explicitly unreliable method,
an observer callback, keyed RPC DI, and clean shutdown. To run the advanced Shooter sample, install
the Aspire workload and follow [its README](samples/Rpc/README.md).

To prepare packages without publishing them:

```powershell
pwsh granville/scripts/pack.ps1
pwsh granville/scripts/publish.ps1 -WhatIf
```

The publish script requires an API key and is not run by the build or bootstrap scripts.

## Versioning and upstream relationship

Granville follows the three-part Orleans version and appends an independent revision:
`10.2.1` becomes `10.2.1.2`. See [BUILDING.md](docs/BUILDING.md) and the
[release sync checklist](docs/ORLEANS-RELEASE-SYNC-CHECKLIST.md) for maintenance procedures.

Granville RPC is MIT-licensed and this project is not affiliated with or endorsed by Microsoft.
Orleans is © Microsoft and MIT-licensed.
