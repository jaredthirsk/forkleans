Fix commits: `50948e335`..`ea6588b36` (this dispositions update was committed after them)

> **Fix-pass dispositions (2026-07-11, Sonnet-class fix stage).** All six findings triaged; every
> one that was actionable is **fixed**, none disputed, none deferred. Summary:
>
> | # | Severity | Disposition |
> |---|---|---|
> | 1 | HIGH | **Fixed** — `RpcClientMultiplexerOptions.ConfigureClient` (required) now configures the transport for each per-server client; missing one throws an actionable error. Reproduced first (the reviewer's own test asserted the `IRpcTransportFactory` DI failure), then flipped to a real end-to-end connect + round-trip call against a live LiteNetLib server. |
> | 2 | MEDIUM | **Fixed** — `GetGrainAsync` added for all five typed-key call shapes (string/Guid/long + both compound). |
> | 3 | MEDIUM | **Fixed** — multiplexer coverage now 5 tests, including a real-server connect/call test that would have caught Finding 1. |
> | 4 | LOW | **Fixed** — the two prescriptive `ShooterZoneDetectionStrategy` snippets in `Zones/*.md` are gone; spatial routing is documented as application code. |
> | 5 | INFORMATIONAL | **No action** — correctly notes `IZoneAwareRpcServer` was reused instead of a new `IZoneProvider`; agreed, that is the better call. |
> | 6 | INFORMATIONAL | **Fixed anyway** — `RpcClientMultiplexer` now implements `IAsyncDisposable`; `Dispose()` keeps the blocking path for `IDisposable` callers. |
>
> Verified: full `test/Rpc` suite **125 passed, 1 skipped (pre-existing Ruffles stress skip), 0
> failed** (Release, `DOTNET_ROLL_FORWARD=Major`).

# WP-F-1 — Adversarial review of the D6 "de-Shooter the framework" commit

Reviewer: automated adversarial review (Sonnet 5). Date: 2026-07-11. **Update 1 (same day):** after
the .NET 8/9 SDKs were installed on this host, the live-AppHost gap noted below was closed — see
"Live AppHost verification (update)" for a direct, positive end-to-end confirmation of zone
assignment via a manual Silo→ActionServer→Bot run (AppHost/DCP orchestration itself was still
broken at this point). **Update 2 (same day):** the DCP failure from Update 1 was root-caused and
fixed (unrelated to D6) — see "AppHost/DCP orchestration fix (update 2)". `Shooter.AppHost` now
starts cleanly via plain `dotnet run` and was reverified running the full multi-zone constellation
(Silo + 4 ActionServers + Client + Bot) with no workarounds, which supersedes Update 1's
manual-startup account as the stronger piece of evidence. **Update 3 (same day):** a user manually
reran plain `dotnet run` in `Shooter.AppHost` and hit an `NU1902` build failure that this report had
only ever worked around per-invocation, not fixed — the whole `OpenTelemetry.*` package group was
bumped 1.10.x → 1.16.0 in `Directory.Packages.props`, clearing the advisory for real (patched as of
1.15.3) and confirmed with a fully flag-free `dotnet run`. The rest of this report is left as
originally written; nothing in it was invalidated.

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
  restore and build cleanly against the rebuilt packages (Release, 0 errors — an unrelated
  pre-existing `NU1902` NuGet-audit-as-error on `OpenTelemetry.Exporter.OpenTelemetryProtocol`
  1.10.0 initially had to be worked around per-build with `-p:WarningsNotAsErrors=NU1902`; **fixed
  for real afterward** by bumping the whole `OpenTelemetry.*` package group to 1.16.0 in
  `Directory.Packages.props` — the advisory (GHSA-4625-4j76-fww9) is patched as of 1.15.3. Plain
  `dotnet build`/`dotnet run` with no flags now succeed; see "AppHost/DCP orchestration fix
  (update 2)" below, which was reverified against this fix too).
  **`Shooter.Silo` and `Shooter.AppHost` initially could not be built** — `AppHost`
  project-references `Shooter.Silo`, which needs `Microsoft.Orleans.*-granville-shim` packages
  produced by `granville/compatibility-tools/type-forwarding-generator` (`TargetFramework:
  net8.0`), and only the .NET 10 SDK/runtime was installed at the time. This was the identical,
  pre-existing environment limitation the Stage 1 implementer already disclosed ("unrelated to
  this change"). **Resolved mid-review**: after .NET 8/9 SDKs were installed on this host, both
  built cleanly. `Shooter.AppHost` then failed to *start* under Aspire/DCP orchestration (unrelated
  to build) — root-caused and fixed too; see "AppHost/DCP orchestration fix (update 2)" below for
  that account, and "Live AppHost verification (update)" for the manual-startup confirmation
  obtained before that second fix landed. With both resolved, a plain `dotnet run` of
  `Shooter.AppHost` now orchestrates Silo + 4 ActionServers + Client + Bot directly, each
  ActionServer receiving a distinct zone. `ZoneRetentionTests.cs` (already in `test/Rpc`, unmodified
  by this commit) remains additional, automated, multi-server coverage of the same
  `IZoneAwareRpcServer` path and also passed.
- **New tests**: 4 new tests added in `test/Rpc/Orleans.Rpc.Tests/RpcClientMultiplexerTests.cs`
  (previously zero tests existed for `RpcClientMultiplexer`/`RpcClientConnection` anywhere in the
  repo — confirmed via `grep -rl RpcClientMultiplexer test/ granville/`). All 4 pass against the
  current code; see "New tests" section below for what each proves.

## Findings, ranked by severity

### 1. [HIGH] `RpcClientMultiplexer` cannot connect to any real server — sync or async

**Disposition: FIXED (`50948e335`).** Confirmed exactly as described — the reviewer's test reproduced it. `RpcClientConnection` now applies a required `RpcClientMultiplexerOptions.ConfigureClient` callback when building each per-server client host, which is where the transport (and any serializer assemblies) are selected; if it is unset, connecting throws a message naming `ConfigureClient`/`UseLiteNetLib()` instead of an opaque DI activation error. `GetGrainAsync_ConnectsAndCompletesARealCall_AgainstALiveServer` now drives the multiplexer end to end against a real LiteNetLib server: connect, async call, then sync call on the now-connected client. The unused `_serviceProvider` field was left in place (it is the multiplexer's DI provider and is now the natural seam for future per-connection service reuse); the transport is taken from `ConfigureClient` rather than reflected out of the parent container, since a parent container need not have an RPC client registered at all**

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

**Disposition: FIXED (`50948e335`).** Confirmed — and the multiplexer's own integration guide already showed `await multiplexer.GetGrainAsync<IMyGrain>("key")`, an overload that did not exist. Added `GetGrainAsync` for all five typed-key shapes (string, `Guid`, `long`, and the two compound-key variants) on `IRpcClientMultiplexer` and `RpcClientMultiplexer`, sharing one `GetClientForGrainAsync` routing/connect helper. The reviewer's reflection canary was inverted into `IRpcClientMultiplexer_EveryGetGrainCallShape_HasAnAsyncCounterpart`, which now guards the invariant instead of documenting its violation**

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

**Disposition: FIXED (`50948e335`).** The gap was real. Coverage is now 5 tests in `RpcClientMultiplexerTests.cs`, including the live-server connect/call test that closes the specific hole this finding named**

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

**Disposition: FIXED (`ea6588b36`).** Both prescriptive snippets rewritten: `Zones/IMPLEMENTATION-SUMMARY.md` now records that `ShooterZoneDetectionStrategy` was deleted in D6 and why, and `Zones/ZONE-DETECTION-GUIDE.md` presents spatial routing as application code (only `GrainTypeBasedZoneDetectionStrategy` ships in the framework). The multiplexer integration guide also gained the now-required `ConfigureClient` block**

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

**Disposition: NO ACTION.** Agreed on both counts: reusing `IZoneAwareRpcServer` is the right call, and the note is worth keeping for anyone grepping for `IZoneProvider`**

The Stage 1 prompt suggested introducing a new `IZoneProvider` abstraction. The actual
implementation reused the already-existing `IZoneAwareRpcServer` interface
(`src/Rpc/Orleans.Rpc.Abstractions/IZoneAwareRpcServer.cs`), already implemented by Shooter's
`ZoneAwareRpcServerAdapter`. This is a reasonable and arguably better call — it avoids a redundant
second abstraction doing the same job — and is consistent with the commit message. Noting it only
so a reader grepping for `IZoneProvider` (as the original prompt and this stage's instructions
both do) doesn't conclude the abstraction is missing; it exists under a different, older name.

### 6. [INFORMATIONAL] `RpcClientMultiplexer.Dispose()` still blocks synchronously on async disposal

**Disposition: FIXED (`50948e335`).** Cheap enough to just close: `IRpcClientMultiplexer` now extends `IAsyncDisposable` and `RpcClientMultiplexer.DisposeAsync()` awaits each connection's teardown. `Dispose()` still blocks, as it must for `IDisposable` callers, but is no longer the only option**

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

**Getting there initially required two workarounds, neither touching reviewed D6/RPC code (the
first was later turned into a real fix — see below; the second remains a build-tooling gap):**

1. `GranvilleSamples.sln` failed to restore on an unrelated `NU1902` NuGet-audit-as-error for
   `OpenTelemetry.Exporter.OpenTelemetryProtocol` 1.10.0 (GHSA-4625-4j76-fww9, a known
   moderate-severity advisory, patched as of 1.15.3). Worked around per-build at first with
   `-p:NuGetAuditMode=direct -p:WarningsNotAsErrors=NU1902`; **fixed for real afterward** by
   bumping the whole `OpenTelemetry.*` package group to `1.16.0` in `Directory.Packages.props` —
   plain `dotnet build`/`dotnet run` now succeed with zero flags and zero warnings.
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
watch API. **This turned out not to be a dev-certificate problem** (see "AppHost/DCP orchestration
fix (update 2)" below for the actual root cause and fix, found after this section was originally
written) — at the time, used the sample's own documented manual-startup fallback instead
(`granville/samples/Rpc/CLAUDE.md`, "Manual Startup" section: Silo → ActionServer → Client/Bot, no
DCP):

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

## AppHost/DCP orchestration fix (update 2)

The DCP SSL failure above was root-caused and fixed after this report was first written — filed
here because it directly upgrades the strength of the live-verification evidence, even though the
bug itself is unrelated to D6/RPC and required no source changes.

**Root cause:** `Shooter.AppHost.csproj` pins `Aspire.AppHost.Sdk` to `9.3.1` (matching
`Microsoft.Extensions.ServiceDiscovery`, also `9.3.1`), but `granville/samples/Rpc/Directory.Packages.props`
still centrally pinned `Aspire.Hosting.AppHost` — the actual hosting library — to `9.0.0`, a version
skew from an incomplete prior upgrade. That pulled in `Aspire.Hosting.Orchestration.linux-x64`
`9.0.0`, whose bundled `dcp` binary (`dcp version` → `{"version":"0.8.13", ...
"buildTimestamp":"2024-10-30T17:18:37Z"}`) has a broken TLS 1.3 server: it accepts the TCP
connection, reads the ClientHello, and closes without responding. Confirmed directly and
reproducibly with `curl`/`openssl s_client` against dcp's own loopback API port (address taken from
the `server:` line of the kubeconfig DCP writes to `/tmp/aspire.*/kubeconfig` at each run) — TLS 1.3
handshakes fail every time, `openssl s_client -tls1_2` against the identical port completes a full,
valid handshake every time. `dcp`'s own internal `dcpctrl` controller-manager subprocess (a separate
Go process) makes an independent TLS connection to the same API and hits the identical bug, so a
client-side-only workaround (e.g. forcing TLS 1.2 for just the `dotnet run` process via
`OPENSSL_CONF`) fixes the AppHost↔dcp connection but not dcpctrl↔dcp, and is insufficient alone.
**Not a dev-certificate issue**: the dev cert is for Kestrel/browser HTTPS endpoints, a completely
different connection than DCP's internal API. (**Erratum, WP-F-2 N2:** this originally read
"`dotnet dev-certs https --check` already showed a valid, trusted cert throughout". That was wrong —
`--check` without `--trust` does not check trust, and on this host the cert is in fact *untrusted*,
as .NET validates against the OpenSSL root store which `dev-certs` cannot write to without root. The
DCP root cause above does not depend on it and stands. The cert being untrusted did, separately,
break the bot's HTTPS registration under AppHost — root-caused in WP-F-2 to `Shooter.AppHost` not
passing `DOTNET_ENVIRONMENT` to the generic-host Bot, and fixed there.)

**Fix:** bumped `Aspire.Hosting.AppHost` to `9.3.1` in `Directory.Packages.props` (commit
`773865ec5`), matching the already-pinned SDK version. This pulls in `dcp` `0.14.1` (built
2025-05-08), which does not have the bug.

**Reverified after the fix**, with no workarounds of any kind: `dotnet run` in `Shooter.AppHost`
now logs `Distributed application started. Press Ctrl+C to shut down.` with zero SSL/DCP errors,
and orchestrates the full constellation directly — Silo, **four** ActionServers, the Blazor Client,
and the Bot, all launched by DCP itself (confirmed via `ps -ef` showing the `dcp`/`dcpctrl`/`dcpproc`
process tree and each `Shooter.*` child under it). Each ActionServer registered with a **distinct**
zone from the Silo's `WorldManagerGrain`:

```
ActionServer registered successfully. Assigned zone: (0, 0)
ActionServer registered successfully. Assigned zone: (1, 0)
ActionServer registered successfully. Assigned zone: (0, 1)
ActionServer registered successfully. Assigned zone: (1, 1)
```

matching CLAUDE.md's documented 1000×1000-unit grid layout, and the RPC handshake again correctly
reported `Server is zone-aware (via IZoneAwareRpcServer), assigned to ZoneId: 0` for the bot's
connection. This four-zone, fully-orchestrated run is strictly stronger evidence than the
single-zone manual-startup run in the section above (more servers, the framework's own real entry
point, no manual environment-variable overrides to route around Aspire) and is now the primary live
confirmation for this report; the manual-startup account is kept for its additional detail (the
`[HEALTH_MONITOR]` client-side confirmation, the two-reconnect repeatability check) but is otherwise
superseded.

At the time of the run above, the NU1902 workaround (`-p:WarningsNotAsErrors=NU1902`) was still
needed for the build step. After the OpenTelemetry package bump (see "Verification performed"),
`dotnet run` in `Shooter.AppHost` with **zero flags, zero environment variables, default (Debug)
configuration** was reverified end to end — same clean startup, same four-zone assignment
((0,0)/(1,0)/(0,1)/(1,1)) — confirming the sample now runs exactly as documented
(`granville/samples/Rpc/CLAUDE.md`, "Using .NET Aspire (Recommended)": `cd Shooter.AppHost &&
dotnet run`) with no caveats at all.

## Verdict

Commit `7733d59e3` does what it claims for the D6 layering violation: `Shooter.*` code is fully
removed from `src/Rpc/**/*.cs`, and the zone-handshake path was confirmed **three ways**:
`ZoneRetentionTests.cs` (multi-server, automated), a manual Silo → ActionServer → Bot run, and —
after both the .NET 8/9 SDK gap and an unrelated DCP/Aspire version-skew bug were resolved — a full
`dotnet run` of `Shooter.AppHost` itself, orchestrating Silo + 4 ActionServers + Client + Bot with
zero workarounds and four distinct zones correctly assigned. The multiplexer sync-over-async claim
is also correct as far as it goes (the new code genuinely never blocks a thread), but it fixed the
blocking without noticing the connection underneath can never succeed — Finding 1 is a real,
currently-shipping defect in the exact file this commit touched, caught only because this stage was
asked to write adversarial tests against previously-untested code. Findings 2-3 are legitimate
scope gaps in the same area. Findings 4-6 are minor/informational.
