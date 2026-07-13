<p align="center">
  <img src="assets/granville-rpc-logo.jpg" alt="Granville RPC logo" width="400px">
</p>

# Granville Orleans — a friendly fork of Microsoft Orleans

**Granville RPC** is an experiment in extending [Microsoft Orleans](https://github.com/dotnet/orleans) into
real-time game networking: keep the Orleans programming model (grains, strongly-typed interfaces,
code-generated serialization, DI-friendly hosting), but run it over **reliable/unreliable UDP** transports
suitable for action games — where the classic Orleans clustered-TCP model is not a fit.

This repository is a *friendly fork*: upstream Orleans source is kept as untouched as possible, everything
Granville-specific lives in [`/granville/`](.) and [`/src/Rpc/`](../src/Rpc/), and all modifications to
upstream files are documented. The upstream `Orleans.sln` still builds and upstream tests still run.

> **Status: working experiment.** The distributed multiplayer [Shooter sample](samples/Rpc/) runs
> (Orleans silo + multiple UDP "action servers" + Blazor client + bots, orchestrated with .NET Aspire),
> with some known bugs still being ironed out. Packages are built and consumed from a local NuGet feed;
> nothing is published to nuget.org yet. See [Project status](#project-status) below.

## Why

Orleans gives you a wonderful model for distributed state: virtual actors, location transparency,
strongly-typed async interfaces, generated serializers. But its networking is built for cluster-internal
TCP — not for thousands of game clients sending 30–60 Hz unreliable position updates.

Granville RPC asks: *what if the action/UDP layer of your game could use the same programming model as
your Orleans backend?* You define grain-like interfaces, the same code generator produces serializers and
proxies, and calls travel over swappable UDP transports ([LiteNetLib](https://github.com/RevenantX/LiteNetLib),
[Ruffles](https://github.com/MidLevel/Ruffles)) with reliable and unreliable delivery. Zone-based servers
replace global clustering; clients connect directly to the server that owns their zone, while a normal
Orleans cluster can coordinate the world behind the scenes.

The intended audience is C# game developers — especially those who already know Orleans and want one
mental model from persistent world state down to the real-time hot path.

## What's in the fork

| Piece | Where | What it is |
|---|---|---|
| **Granville RPC** | [`/src/Rpc/`](../src/Rpc/) | The UDP RPC framework itself (`Granville.Rpc.*` packages). Kept under `/src/` because we'd love to see upstream adopt it. [README](../src/Rpc/README.md), [docs](../src/Rpc/docs/). |
| **Renamed Orleans assemblies** | build system | Orleans assemblies build as `Granville.Orleans.*` (same `Orleans` C# namespaces) so the fork never impersonates official `Microsoft.Orleans.*` packages on NuGet. |
| **Compatibility shims** | [`compatibility-tools/`](compatibility-tools/) | Type-forwarding `Microsoft.Orleans.*-granville-shim` packages and an assembly-redirect approach, so third-party Orleans extensions (e.g. UFX.Orleans.SignalRBackplane) work against the renamed assemblies. |
| **Shooter sample** | [`samples/Rpc/`](samples/Rpc/) | Distributed multiplayer space shooter: Orleans silo for world coordination, zone-owning UDP action servers, Blazor client, bots, Aspire orchestration, zone handoff. |
| **Benchmarks** | [`benchmarks/`](benchmarks/) | Raw-transport and end-to-end benchmarking framework with network-condition emulation (LAN/WiFi/4G/congested profiles). |
| **Build & fork maintenance** | [`scripts/`](scripts/), [`fork-maintenance/`](fork-maintenance/) | Build/pack scripts and the authoritative list of [modifications to upstream](fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md). |
| **Docs** | [`docs/`](docs/) | Architecture, building, packaging strategy. Start with [BUILDING.md](docs/BUILDING.md) and [INDEX.md](docs/INDEX.md). |

### Naming strategy

To avoid any confusion with official Microsoft packages:

| | Package prefix | DLL prefix | C# namespace |
|---|---|---|---|
| Official Orleans | `Microsoft.Orleans` | `Orleans` | `Orleans` |
| Granville-built Orleans | `Granville.Orleans` | `Granville.Orleans` | `Orleans` |
| Granville RPC | `Granville.Rpc` | `Granville.Rpc` | `Granville.Rpc` |
| Compatibility shims | `Microsoft.Orleans` + `-granville-shim` version suffix | `Orleans` (type-forwarding only) | `Orleans` |

Why rename at all? Granville RPC needs access to a handful of Orleans internals (`InternalsVisibleTo`),
which forces us to rebuild ~5 Orleans assemblies. Renaming everything keeps the official NuGet namespace
clean; the shims give third-party packages that expect `Microsoft.Orleans.*` a working bridge. (If upstream
Orleans ever granted `InternalsVisibleTo` to Granville assemblies, most of this machinery could disappear.)

### Versioning

Granville tracks upstream Orleans versions and appends a fourth revision number:
upstream `9.1.2` → Granville `9.1.2.N`. The intent is to release in lockstep with Orleans releases.

## Quick start

Prerequisites: PowerShell 7 (`pwsh`) and the .NET 10 SDK. The front-door sample is
`HelloRpc`; it does not require the .NET Aspire workload.

```bash
# From the repository root: build packages, configure the local feed, build, and run HelloRpc
pwsh granville/scripts/bootstrap.ps1

```

See [the HelloRpc README](samples/HelloRpc/README.md) for the small reliable/unreliable RPC and
observer example. To run the advanced Shooter sample instead (Aspire AppHost starts silo, action
servers, client, and bots):

```bash
cd granville/samples/Rpc/Shooter.AppHost
dotnet run
```

See [docs/BUILDING.md](docs/BUILDING.md) for details and [samples/Rpc/README.md](samples/Rpc/README.md)
for the sample walkthrough.

## Project status

*As of mid-2026.* For the full picture see the
[project assessment](docs/PROJECT-ASSESSMENT-2026-07.md) (viability, audiences, scorecard), the
[critical architecture review](docs/CRITICAL-REVIEW-2026-07.md) (what we got right and wrong), and
the [roadmap](ROADMAP.md) (prioritized work plan to a public alpha).

**Working:**
- Core RPC framework: client, server, code generation, keyed-DI coexistence with Orleans in one process
- LiteNetLib and Ruffles transports, swappable at configuration time
- Shooter demo end-to-end: multiple zone servers, zone transitions with server handoff, bots
- Benchmarking framework with network-condition emulation; measured RPC overhead ~1 ms over raw transport
- Compatibility story: type-forwarding shims and assembly redirects, validated with UFX SignalR backplane

**Rough edges / known gaps:**
- Assorted gameplay-level bugs in the Shooter demo (see [samples/Rpc/KNOWN-ISSUES.md](samples/Rpc/KNOWN-ISSUES.md) and `samples/Rpc/issues/`)
- Fork currently tracks Orleans 9.1.2; catching up to the latest upstream release is planned
- Packages are local-feed only; not yet published to nuget.org
- Documentation is extensive but written during active development — expect some stale corners

**Origins:** this project began in mid-2025 as a dual experiment — how far AI-assisted development
(Claude Code) could carry a nontrivial fork, and whether Orleans could be bent into a gaming-grade
reliable-UDP library. The experiment is considered a success; the current phase is deciding whether and
how to polish it into something generally useful for the Orleans and C# game-dev communities.

## Relationship to upstream

- Upstream files are modified as little as possible; every change is logged in
  [fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md](fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md)
- `Orleans.sln` and the upstream tests under `/test/` are expected to keep working
- `/src/Rpc/` is deliberately structured as a candidate for upstream adoption
- Repository layout rules: [REPO-ORGANIZATION.md](REPO-ORGANIZATION.md)

This fork is not affiliated with or endorsed by Microsoft. Orleans is © Microsoft, MIT-licensed;
this fork and the Granville additions are MIT-licensed as well.
