# WP-F-1 — Adversarial review of the D6 "de-Shooter the framework" commit

Reviewer: automated adversarial review (Sonnet 5). Date: 2026-07-11. **Update (same day):** after
the .NET 8/9 SDKs were installed on this host, the live-AppHost gap noted below was closed — see
"Live AppHost verification (update)" for a direct, positive end-to-end confirmation of zone
assignment. The rest of this report is left as originally written; nothing in it was invalidated.

Scope: CRITICAL-REVIEW-2026-07 item **D6** ("Zone routing in the framework — right idea, layering
violation in execution"). Commit reviewed (most recent D6/1.6 commit on `main`):

- `7733d59e3` — fix(rpc): de-Shooter the framework and fix multiplexer sync-over-async (ROADMAP 1.6 / D6)

Paths: `src/Rpc/Orleans.Rpc.Server/RpcServer.cs`, `src/Rpc/Orleans.Rpc.Client/GranvilleRpcProvider.cs`,
`src/Rpc/Orleans.Rpc.Client/RpcGrainReferenceActivatorProvider.cs`,
`src/Rpc/Orleans.Rpc.Client/Runtime/RpcGrainReferenceRuntime.cs`,
`src/Rpc/Orleans.Rpc.Client/Multiplexing/*.cs`,
`src/Rpc/Orleans.Rpc.Client/Zones/ShooterZoneDetectionStrategy.cs` (deleted).

## Summary

The core claim of the commit holds: all `Shooter.*`-specific code (reflection probe for
`Shooter.ActionServer.Simulation.IWorldSimulation`, `"Shooter"` string-convention checks, the dead
`ShooterZoneDetectionStrategy`) is gone from `src/Rpc/**/*.cs`, zone assignment now flows solely
through the pre-existing `IZoneAwareRpcServer` abstraction, and the full `test/Rpc` suite passes
(120/121, 1 pre-existing Ruffles skip, reproduced independently in this review). A live
Silo→ActionServer→Bot run (see the update below) directly confirmed the rewritten handshake path
assigns and reports zones correctly end to end. However, writing
the adversarial tests this stage was asked to write surfaced a **severe, pre-existing bug** in the
exact file this commit modified (`RpcClientMultiplexer`/`RpcClientConnection`): the multiplexer
cannot connect to any real server at all, sync or async. That bug predates this commit but was
never caught because `RpcClientMultiplexer` had zero test coverage before this review — which is
itself a finding, since this very commit touched that file's connection-establishment code without
adding any.

## Verification performed

- **`grep -ri shooter src/Rpc/ --include=*.cs`** → empty. Confirmed true; no renamed-but-coupled
  conventions found. (Non-`.cs` docs under `src/Rpc/docs/` and two files under
  `Orleans.Rpc.Client/Zones/*.md` still mention Shooter — see Finding 4.)
- **Build**: `Orleans.Rpc.Client` and `Orleans.Rpc.Server` both build with 0 errors (Release).
- **Full `test/Rpc` suite**: `dotnet test test/Rpc/Orleans.Rpc.Tests` → **124 passed, 1 skipped
  (pre-existing Ruffles stress test), 0 failed** (120/1 before this review's 4 new tests were
  added; matches the commit's claimed 120/121 exactly).
- **Package verification**: `Artifacts/Release/Granville.Rpc.Client.9.1.2.203.nupkg` and
  `Granville.Rpc.Server.9.1.2.203.nupkg` were unzipped and their DLLs inspected directly (`strings`
  over the metadata). `Granville.Rpc.Client.dll` contains `GetGrainAsync`/`TryGetClient`;
  `Granville.Rpc.Server.dll` contains no `IWorldSimulation`/`Shooter.ActionServer` strings. The
  local NuGet feed genuinely reflects the reviewed commit, not a stale prior build.
- **Shooter sample build**: `Shooter.ActionServer`, `Shooter.Client`, `Shooter.Client.Common`
  restore and build cleanly against the rebuilt packages (Release, 0 errors — one unrelated
  pre-existing `NU1902` NuGet-audit-as-error on `OpenTelemetry.Exporter.OpenTelemetryProtocol`
  had to be suppressed with `-p:WarningsNotAsErrors=NU1902`, unrelated to this change).
  **`Shooter.Silo` and `Shooter.AppHost` initially could not be built** — `AppHost`
  project-references `Shooter.Silo`, which needs `Microsoft.Orleans.*-granville-shim` packages
  produced by `granville/compatibility-tools/type-forwarding-generator` (`TargetFramework:
  net8.0`), and only the .NET 10 SDK/runtime was installed at the time. This was the identical,
  pre-existing environment limitation the Stage 1 implementer already disclosed ("unrelated to
  this change"). **Resolved mid-review**: after .NET 8/9 SDKs were installed on this host, both
  built cleanly and a live Silo→ActionServer→Bot run directly confirmed zone assignment end to
  end — see "Live AppHost verification (update)" below for the full account, including two
  build-machinery workarounds that were needed to get there (neither touching reviewed code).
  `ZoneRetentionTests.cs` (already in `test/Rpc`, unmodified by this commit) remains additional,
  automated, multi-server coverage of the same `IZoneAwareRpcServer` path and also passed.
- **New tests**: 4 new tests added in `test/Rpc/Orleans.Rpc.Tests/RpcClientMultiplexerTests.cs`
  (previously zero tests existed for `RpcClientMultiplexer`/`RpcClientConnection` anywhere in the
  repo — confirmed via `grep -rl RpcClientMultiplexer test/ granville/`). All 4 pass against the
  current code; see "New tests" section below for what each proves.

## Findings, ranked by severity

### 1. [HIGH] `RpcClientMultiplexer` cannot connect to any real server — sync or async

`RpcClientConnection.EnsureConnectedAsync` (`src/Rpc/Orleans.Rpc.Client/Multiplexing/RpcClientConnection.cs:126-136`)
builds a throwaway `IHost` per connection:

```csharp
var hostBuilder = Host.CreateDefaultBuilder()
    .ConfigureServices((context, services) => { services.AddLogging(); })
    .UseOrleansRpcClient(rpcBuilder =>
    {
        rpcBuilder.ConnectTo(_serverDescriptor.HostName, _serverDescriptor.Port);
    })
    .Build();
```

It never calls `rpcBuilder.UseLiteNetLib()` / `.UseRuffles()`, and never reuses the
`IServiceProvider` passed into `RpcClientConnection`'s constructor (`_serviceProvider` is stored in
a field and read nowhere else in the class). `DefaultRpcClientServices` deliberately registers no
default `IRpcTransportFactory` — the framework requires the host application to opt into a
transport. Because `EnsureConnectedAsync` never does, DI activation of `OutsideRpcClient` fails for
*every* connection attempt:

```
System.InvalidOperationException: Unable to resolve service for type
'Granville.Rpc.Transport.IRpcTransportFactory' while attempting to activate
'Granville.Rpc.OutsideRpcClient'.
```

This is **not introduced by commit `7733d59e3`** — `EnsureConnectedAsync`'s body is untouched by
that diff (only `TryGetClient` was added nearby). It is a pre-existing bug that this stage's
adversarial testing happened to surface, because writing the first-ever multiplexer test that
actually tries to connect (`GetGrainAsync_GrainIdOverload_FailsBecauseConnectionNeverSelectsATransport`)
immediately hits it. It plausibly explains why `RpcClientMultiplexer` has **zero consumers anywhere
in this repository** (confirmed via `grep -rn IRpcClientMultiplexer granville/samples/`) — it may
never have worked end to end. Flagging as high severity because: (a) this commit's own message
claims "a new `GetGrainAsync` path does the awaiting properly," which is true of the *awaiting* but
irrelevant if the awaited operation can never succeed; (b) the multiplexer is presented in
`src/Rpc/docs/multiplexer/*` as a real, documented feature for multi-server game deployments — an
adopter following that documentation today gets an opaque DI exception with no indication the
feature itself is non-functional.

**Suggested fix (not applied — out of scope for this review):** either have
`RpcClientConnection.EnsureConnectedAsync` copy the transport registration from the multiplexer's
own `IServiceProvider` (the one already passed to its constructor), or require/document that
`IServerDescriptor`/`RpcClientMultiplexerOptions` carries an explicit transport selector that
`EnsureConnectedAsync` applies.

### 2. [MEDIUM] `GetGrainAsync` only covers the `GrainId` overload; the six typed-key overloads have no async alternative

`IRpcClientMultiplexer` declares one async grain accessor,
`GetGrainAsync<TGrainInterface>(GrainId grainId)`. The six other `GetGrain` overloads — string,
`Guid`, `long`, and their compound-key variants (the shapes every `IGrainWithStringKey` /
`IGrainWithGuidKey` / `IGrainWithIntegerKey` grain interface actually uses in practice) — have **no
async counterpart**. When one of those overloads hits the new fail-fast path (server not yet
connected, or a genuinely-async custom routing strategy), the exception message says:

> "...or use the async grain APIs instead of the synchronous `GetGrain` overloads..."

but no async API exists for that call shape — the only async escape hatch requires the caller to
already have a raw `GrainId`, which is not how `IGrainWithStringKey` consumers normally obtain
grain references. This is the same "defined-but-unwired" pattern the critical review calls out
elsewhere (D3): the fix trades a working-but-blocking call for a hard failure with a documented
workaround that doesn't exist for 6 of 7 call shapes. Confirmed by
`IRpcClientMultiplexer_GetGrainAsync_OnlyCoversTheGrainIdOverload` (new test, passes today —
i.e., the gap is real and current).

### 3. [MEDIUM] `RpcClientMultiplexer` had zero test coverage prior to this review, despite this commit modifying its connection-establishment logic

`grep -rl RpcClientMultiplexer test/ granville/ --include=*.cs` returned nothing before this
review. The commit under review changed `SelectServerForGrain`, `GetRpcClient`, and added
`GetGrainAsync`/`GetRpcClientAsync`/`TryGetClient` — all in this untested file — and its own
"Verified" section only mentions the `test/Rpc` suite total (120/121), which contained no
multiplexer assertions at all. Finding 1 above is a direct consequence: a real-connection test
would have caught the missing-transport bug immediately. Zone-handshake coverage
(`IZoneAwareRpcServer`) is *not* part of this gap — `ZoneRetentionTests.cs` already covers it well
(three tests, multi-server, real transport, reconnect + failure scenarios) — but that file predates
this commit and wasn't the surface this commit actually changed.

### 4. [LOW] Stale docs point at the deleted `ShooterZoneDetectionStrategy`

`src/Rpc/Orleans.Rpc.Client/Zones/IMPLEMENTATION-SUMMARY.md` and
`src/Rpc/Orleans.Rpc.Client/Zones/ZONE-DETECTION-GUIDE.md` still say:

```csharp
builder.UseZoneDetectionStrategy<ShooterZoneDetectionStrategy>();
```

`ShooterZoneDetectionStrategy.cs` was deleted by this commit. Most other Shooter-mentioning docs
under `src/Rpc/docs/` are historical narrative (post-mortems, "the Shooter sample demonstrates X")
and are reasonably left as-is per Stage 1's note, but these two are prescriptive how-to snippets
sitting right next to the code they describe — a reader following them today gets a compile error
(`CS0246: The type or namespace name 'ShooterZoneDetectionStrategy' could not be found`) with no
clue why. Low severity (docs only, easy fix) but worth a follow-up edit.

### 5. [INFORMATIONAL] Implementation used the pre-existing `IZoneAwareRpcServer`, not a new `IZoneProvider`

The Stage 1 prompt suggested introducing a new `IZoneProvider` abstraction. The actual
implementation reused the already-existing `IZoneAwareRpcServer` interface
(`src/Rpc/Orleans.Rpc.Abstractions/IZoneAwareRpcServer.cs`), already implemented by Shooter's
`ZoneAwareRpcServerAdapter`. This is a reasonable and arguably better call — it avoids a redundant
second abstraction doing the same job — and is consistent with the commit message. Noting it only
so a reader grepping for `IZoneProvider` (as the original prompt and this stage's instructions
both do) doesn't conclude the abstraction is missing; it exists under a different, older name.

### 6. [INFORMATIONAL] `RpcClientMultiplexer.Dispose()` still blocks synchronously on async disposal

`Dispose()` (`RpcClientMultiplexer.cs:465-477`) calls
`Task.WaitAll(_connections.Values.Select(c => c.DisposeAsync().AsTask()).ToArray())` — blocking the
calling thread until every connection's `IHost.StopAsync()` completes. This is a residual
sync-over-async spot in the multiplexer that the review prompt asked to hunt for. Severity is low:
`RpcClientMultiplexer` implements only `IDisposable` (not `IAsyncDisposable`), so there is no
async-native alternative available to callers, and disposal is not on the latency-sensitive
request-routing path D6 targeted. Not touched by this commit's diff. Flagging for completeness,
not urgency.

## New tests added

`test/Rpc/Orleans.Rpc.Tests/RpcClientMultiplexerTests.cs` (new file, 4 tests, all passing):

1. `GetGrain_StringKeyOverload_FailsFastInsteadOfBlocking_WhenServerNotConnected` — registers a
   server without eager-connect, calls the sync string-key `GetGrain`, and asserts it throws
   immediately (`< 2s`, not the ~10s connection-timeout the pre-fix blocking call could have taken
   against an unreachable port) with the documented "not connected yet... async grain APIs"
   message. Confirms the core sync-over-async fix for this overload.
2. `GetGrain_ThrowsClearException_WhenRoutingStrategyIsGenuinelyAsynchronous` — a custom
   `IGrainRoutingStrategy` that actually awaits (`Task.Delay(50)`, not a `Task.FromResult` wrapper)
   causes the sync `GetGrain` to fail fast with a clear "did not resolve synchronously" message
   instead of silently blocking on it. Confirms `SelectServerForGrain`'s `task.IsCompleted` guard
   works for a genuinely-async strategy, not just the built-in synchronous ones.
3. `IRpcClientMultiplexer_GetGrainAsync_OnlyCoversTheGrainIdOverload` — reflection-based canary
   documenting Finding 2: asserts there are multiple typed-key sync `GetGrain` overloads and
   exactly one async overload, covering only `GrainId`. Should be revisited/removed if the gap is
   ever closed.
4. `GetGrainAsync_GrainIdOverload_FailsBecauseConnectionNeverSelectsATransport` — end-to-end
   against a real, live LiteNetLib server: proves the sync `GetGrain(GrainId)` still fails fast
   (as designed) and was *written* to prove the async escape hatch connects and completes a real
   call, but instead documents Finding 1 — `GetGrainAsync` throws because the connection it builds
   never resolves `IRpcTransportFactory`. The test currently asserts the actual (broken) behavior;
   flip it to assert success once Finding 1 is fixed.

Full suite after these additions: **124 passed, 1 skipped, 0 failed** (`dotnet test
test/Rpc/Orleans.Rpc.Tests`, Release, `DOTNET_ROLL_FORWARD=Major`).

## Live AppHost verification (update)

The .NET 8/9 SDKs were installed on this host after the initial review pass, which unblocked the
`granville/compatibility-tools/type-forwarding-generator` (net8.0) and let the full sample —
including `Shooter.Silo` and `Shooter.AppHost` — build for the first time in this environment.

**Getting there required two build-machinery workarounds, neither of which touched reviewed code:**

1. `GranvilleSamples.sln` failed to restore on an unrelated `NU1902` NuGet-audit-as-error for
   `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.10.0 (a known moderate-severity advisory in a
   transitive dependency of `Shooter.ServiceDefaults`). Worked around per-build with
   `-p:NuGetAuditMode=direct -p:WarningsNotAsErrors=NU1902`; not a WP-F/D6 issue and not fixed.
2. `granville/scripts/build-shims.ps1`'s packaging step (`package-shims-direct.ps1`) skipped
   `Microsoft.Orleans.CodeGenerator`/`Microsoft.Orleans.Analyzers` shim packages with "DLL not
   found" — it looks for `Orleans.CodeGenerator.dll`/`Orleans.Analyzers.dll` under
   `granville/compatibility-tools/shims-proper/`, a directory `generate-individual-shims.ps1`
   never populates for those two projects. Root cause: `Directory.Build.targets` and
   `Orleans.CodeGenerator.csproj`/`Orleans.Analyzers.csproj` **deliberately** keep those two
   assemblies' physical names as `Orleans.CodeGenerator`/`Orleans.Analyzers` even under
   `BuildAsGranville=true` ("Always keep the assembly name... for compatibility") — only their
   `PackageId` changes to `Granville.Orleans.*`. No type-forwarding is actually needed for them
   (there's only ever one assembly name), but the shim-packaging script doesn't know that and
   still expects a `shims-proper/` copy to exist. Worked around locally by copying the two already-built
   `netstandard2.0` DLLs into `shims-proper/` by hand before re-running
   `package-shims-direct.ps1`, which then produced correct
   `Microsoft.Orleans.{CodeGenerator,Analyzers}.9.1.2.203-granville-shim.nupkg` packages (same
   pattern as the other 10). **This is a pre-existing build-tooling gap, filed here as informational
   only** — it's squarely the kind of `granville/scripts/` fragility flagged separately by
   CRITICAL-REVIEW-2026-07 item D11, not part of D6's scope, and no source or script file was
   changed to work around it (copies were made directly into gitignored `bin`/`shims-proper`
   output directories, discarded after this verification).

**With both packages available, `Shooter.Silo` and `GranvilleSamples.sln` (all 9 projects,
including `Shooter.AppHost`) built cleanly, 0 errors.**

`Shooter.AppHost` itself failed to start under its normal Aspire/DCP orchestration (`dotnet run`
in `Shooter.AppHost/`) with a DCP-internal SSL handshake failure against its loopback Kubernetes-style
watch API — a dev-certificate/Aspire-tooling issue orthogonal to D6 and RPC. Used the sample's own
documented manual-startup fallback instead (`granville/samples/Rpc/CLAUDE.md`, "Manual Startup"
section: Silo → ActionServer → Client/Bot, no DCP):

1. **Silo** (`dotnet run --urls http://localhost:7071`) came up clean, `WorldManagerGrain` activated
   with 0 registered ActionServers.
2. **ActionServer** (`dotnet run --urls http://localhost:7072`, `Orleans__SiloUrl=http://localhost:7071`)
   registered with the Silo and logged:
   ```
   ActionServer registered successfully. Assigned zone: (0, 0)
   ```
3. **Bot** (`dotnet run -- --SiloUrl http://localhost:7071/`) connected over real UDP (LiteNetLib)
   and completed a real RPC handshake. The ActionServer log shows, **twice**, across two separate
   client connections (the bot reconnected due to an unrelated issue — see below):
   ```
   Received handshake from client d90bc1ac..., protocol version 2
   Server is zone-aware (via IZoneAwareRpcServer), assigned to ZoneId: 0
   Sending handshake acknowledgment to 127.0.0.1:33372 (ConnectionId: 0) with 12 grains in manifest, ZoneId: 0
   ```
   and the bot's own log confirms receipt:
   ```
   [HEALTH_MONITOR] Connected to server for zone (0,0)
   ```

This is a direct, positive, live confirmation that the exact code path this commit rewrote —
`RpcServer.HandleHandshake` resolving `IZoneAwareRpcServer` from DI instead of reflecting for
`Shooter.ActionServer.Simulation.IWorldSimulation` — works correctly end to end: Silo's grain-based
zone assignment (`(0,0)`) flows through `ZoneAwareRpcServerAdapter.GetZoneId()` (→ `zoneId = X*1000+Y
= 0`), into the handshake ack, and is correctly received and matched by the client, repeatably
across reconnects.

**Unrelated observation, noted but out of scope for D6:** once connected, the bot's `GetWorldState`
polling loop failed repeatedly and reconnected in a loop:
```
RPC call to Shooter.Shared.RpcInterfaces.IGameGranule.GetWorldState on grain game-granule/game
failed: Unreliable or ReliableSequenced packet size exceeded maximum of 1023 bytes, Check allowed
size by GetMaxSinglePacketSize()
```
284 occurrences in ~75 seconds of bot runtime. This is a world-state payload/MTU issue in the game
loop, not the handshake/zone-assignment path this commit touched (`RpcServer.HandleHandshake` isn't
on this call path, and `7733d59e3`'s diff doesn't touch `GetWorldState` or packet framing). It
didn't prevent observing correct zone assignment — the handshake succeeded and reported the correct
zone on every one of the repeated reconnects — but it did prevent sustained steady-state gameplay.
Flagging only so it isn't mistaken for a D6 regression by a future reader of this file; not
investigated further here.

## Verdict

Commit `7733d59e3` does what it claims for the D6 layering violation: `Shooter.*` code is fully
removed from `src/Rpc/**/*.cs`, and the zone-handshake path was confirmed **both** by
`ZoneRetentionTests.cs` (multi-server, automated) **and**, after .NET 8/9 became available, by a
live Silo → ActionServer → Bot run showing correct zone assignment through the rewritten
`IZoneAwareRpcServer` handshake path end to end, repeatably. The multiplexer sync-over-async claim
is also correct as far as it goes (the new code genuinely never blocks a thread), but it fixed the
blocking without noticing the connection underneath can never succeed — Finding 1 is a real,
currently-shipping defect in the exact file this commit touched, caught only because this stage was
asked to write adversarial tests against previously-untested code. Findings 2-3 are legitimate
scope gaps in the same area. Findings 4-6 are minor/informational.
