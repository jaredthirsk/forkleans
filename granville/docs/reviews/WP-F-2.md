Fix commits: `559a6c4ef`..`b8681fec8` (this dispositions update was committed after them)

> **Fix-pass dispositions (2026-07-11, round-2 fix stage, Opus 4.8).** All five round-2 findings
> triaged; every one is **fixed**, none disputed, none deferred. Part 1's verification of the WP-F-1
> dispositions needed no action — it confirms them.
>
> | # | Severity | Disposition |
> |---|---|---|
> | N1 | MEDIUM | **Fixed** — confirmed exactly as reported (`.203` package built 00:43, fix commit 03:23, `strings` over its DLL finds zero `ConfigureClient`). Revision bumped to **`.204`** and all Granville/RPC/shim packages rebuilt, so `.204` carries the fix and `.203` keeps meaning what it always meant. |
> | N2 | LOW | **Fixed, and root-caused past where the review stopped.** The dev-cert claim in WP-F-1 is indeed wrong (`--check` without `--trust` does not check trust; corrected in `WP-F-1.md`). But the bot's HTTPS failure is **not** a host-environment quirk — it is a real bug in `Shooter.AppHost`, now fixed. The bot leg of WP-F-1's AppHost evidence reproduces again. |
> | N3 | LOW | **Fixed** — `GetGrainAsync` added for all five *untyped* `GetGrain` shapes; the reflection guard is unscoped, so it now covers the invariant the exception message asserts rather than being scoped to make itself pass. Chose this over rewording the message. |
> | N4 | LOW | **Fixed** — `ConfigureClient` is now validated in `RpcClientMultiplexer`'s constructor (so it fails at DI resolution / startup), not only at first connect where both registration paths swallow it into a log line. The connect-time check stays as defence in depth. |
> | N5 | INFO | **Fixed** — the dead `_serviceProvider` is gone from `RpcClientConnection`, which made the multiplexer's own one dead too, so the public constructor no longer takes an `IServiceProvider` (**breaking API change**, see N5 below). The per-connection generic-host cost is now documented on the type. |
>
> Also closed: WP-F-2's caveat on WP-F-1 Finding 6 (`DisposeAsync` had no behavioural test) — there
> is one now.
>
> Verified: full `test/Rpc` suite **128 passed, 1 skipped (pre-existing Ruffles stress skip), 0
> failed**. Each of the three new guards was confirmed to fail against pre-fix behaviour by surgical
> reversion, not merely to pass. Shooter AppHost re-run flag-free: four distinct zones **plus** a
> successful bot registration and zone-aware handshake.

# WP-F-2 — Verification review of the WP-F-1 fix pass

Reviewer: automated adversarial review (Opus 4.8). Date: 2026-07-11.

Scope: verify the dispositions recorded at the top of `granville/docs/reviews/WP-F-1.md`, check the
fixes for regressions, re-run the Shooter zone-routing check, and do one more adversarial pass over
the changed code as if this were a first review.

Fix commits reviewed (as declared in WP-F-1's header line, and confirmed against `git log`):

- `50948e335` — fix(rpc): make RpcClientMultiplexer connections actually work (WP-F-1 F1/F2/F6)
- `ea6588b36` — docs(rpc): de-Shooter zone-detection docs; document required ConfigureClient (WP-F-1 F4/F1)
- (`0187e0b78` — the dispositions doc-update itself, no code)

Diff surface since the originally-reviewed commit `7733d59e3` is exactly four source files
(`Multiplexing/{IRpcClientMultiplexer,RpcClientConnection,RpcClientMultiplexer,RpcClientMultiplexerOptions}.cs`)
plus three markdown files. Nothing else in `src/Rpc/` moved.

## Bottom line

**All six dispositions verify.** Every "fixed" item has a test, and I confirmed by surgical
reversion that the tests genuinely fail against pre-fix behaviour (not just that they pass now).
The rejected item's reasoning holds. Nothing was deferred. The D6 core claim still holds
(`grep -ril shooter src/Rpc/ --include=*.cs` → empty), and the Shooter zone-routing path reproduces
end to end.

**Two things do not hold up**, neither of them a defect in the fix logic itself:

- **N1 [MEDIUM] The fix is not in the shipped package.** `Artifacts/Release/Granville.Rpc.Client.9.1.2.203.nupkg`
  was built at 00:43, ~2h40m *before* the fix commit (03:23), and its DLL contains no `ConfigureClient`.
  The local feed still ships the broken, cannot-connect multiplexer under version `9.1.2.203` —
  the same version number the source at HEAD now claims.
- **N2 [LOW, evidence quality] WP-F-1's dev-certificate claim is wrong**, and as a result the bot leg
  of its AppHost evidence does not reproduce on this host today. Zone assignment itself does (below).

Plus three residual/adversarial findings (N3–N5), all LOW/INFO.

---

## Part 1 — Disposition verification

### Finding 1 [HIGH] — "Fixed" ✅ verified, with a real pre-fix reproduction

The fix is what the disposition says: `RpcClientMultiplexerOptions.ConfigureClient` (an
`Action<IRpcClientBuilder>`) is applied inside `RpcClientConnection.EnsureConnectedAsync`'s
`UseOrleansRpcClient(...)` callback, and a null one is rejected up front with a message naming
`ConfigureClient` and `UseLiteNetLib()`.

I did not take the new test at face value. I surgically reverted *only* the fix behaviour in the
working tree (deleted the null-guard and the `_options.ConfigureClient(rpcBuilder);` line, leaving
the option and the tests intact) and re-ran the multiplexer tests:

```
Failed  RpcClientMultiplexerTests.ConnectingWithoutConfigureClient_ThrowsAnActionableError
Failed  RpcClientMultiplexerTests.GetGrainAsync_ConnectsAndCompletesARealCall_AgainstALiveServer
Failed!  - Failed: 2, Passed: 3, Skipped: 0, Total: 5
```

and the failure reason is verbatim the bug WP-F-1 reported:

```
System.InvalidOperationException : Failed to connect to server s1 at 127.0.0.1:11913
---- System.InvalidOperationException : Unable to resolve service for type
     'Granville.Rpc.Transport.IRpcTransportFactory' while attempting to activate
     'Granville.Rpc.OutsideRpcClient'.
```

Working tree restored afterwards (`git status` clean). So the test does not merely pass — it fails
for the right reason on pre-fix code, against a real, live LiteNetLib server, and the fix flips it.
This is the strongest single piece of evidence in the fix pass and it is sound.

### Finding 2 [MEDIUM] — "Fixed" ✅ verified, but see N3 (partially closed)

All five typed-key `GetGrainAsync` shapes exist on both `IRpcClientMultiplexer` and
`RpcClientMultiplexer`, sharing one `GetClientForGrainAsync` helper. I checked the routing keys
match the sync overloads exactly (`primaryKey`, `Guid.ToString()`, `long.ToString()`,
`$"{primaryKey}+{keyExtension}"`) — so a grain routes to the same server whether you take the sync
or async path. Good; that would have been an easy way to introduce a split-brain routing bug.

The reflection guard `IRpcClientMultiplexer_EveryGetGrainCallShape_HasAnAsyncCounterpart` has
teeth: I commented out the string-key async overload and it failed with the correct diagnostic
(`GetGrain overloads with no GetGrainAsync counterpart: String,String`), rather than passing
vacuously. Restored.

Caveat recorded as **N3** below: the guard is scoped to generic overloads only, and the five
*untyped* `GetGrain` shapes still have no async counterpart while still emitting the "use the async
grain APIs" message.

### Finding 3 [MEDIUM] — "Fixed" ✅ verified

`RpcClientMultiplexerTests.cs` now has 5 tests, including the live-server connect/round-trip test
that would have caught Finding 1. Full suite at HEAD, reproduced independently:

```
Passed!  - Failed: 0, Passed: 125, Skipped: 1, Total: 126  (Release, DOTNET_ROLL_FORWARD=Major)
```

The 1 skip is the pre-existing Ruffles stress test. Matches the fix pass's claim exactly.

### Finding 4 [LOW] — "Fixed" ✅ verified

`grep -rn "UseZoneDetectionStrategy<" src/Rpc/` now returns only the extension-method definitions
plus doc snippets referencing `GrainTypeBasedZoneDetectionStrategy` (which exists, in
`Zones/GrainTypeBasedZoneDetectionStrategy.cs`) and `MySpatialZoneDetectionStrategy` (clearly framed
as the reader's own class, in a section that explains spatial routing is application code). No
reference to the deleted `ShooterZoneDetectionStrategy` survives as a prescriptive snippet;
`IMPLEMENTATION-SUMMARY.md` records its deletion and why. A reader following these docs today gets
working code. Verified.

### Finding 5 [INFORMATIONAL] — "No action" ✅ reasoning holds

`src/Rpc/Orleans.Rpc.Abstractions/IZoneAwareRpcServer.cs` exists and is the abstraction the
handshake resolves from DI (confirmed live below). Reusing it instead of minting an `IZoneProvider`
is the right call, and the note remains useful for anyone grepping for the name the original prompt
used. Nothing to do.

### Finding 6 [INFORMATIONAL] — "Fixed anyway" ✅ verified, with a caveat

`IRpcClientMultiplexer : IDisposable, IAsyncDisposable`; `RpcClientMultiplexer.DisposeAsync()`
awaits each connection's teardown, `Dispose()` retains the blocking `Task.WaitAll` path for
`IDisposable` callers, and both funnel through a shared `DisposeCore()`. Double-disposal is safe
(`_disposed` short-circuits, and `RpcClientConnection.DisposeAsync` is itself idempotent).

Caveat: **there is no behavioural test for `DisposeAsync`.** It is only exercised as test teardown
(`await mux.DisposeAsync()` in `finally` blocks), which proves it compiles and doesn't throw — not
that it actually stops the per-connection hosts, nor that `Dispose()` after `DisposeAsync()` is
safe. That is a thin proof for a disposition claiming "fixed". Severity is genuinely low (this was
an INFORMATIONAL finding to begin with), so I am not asking for a test; noting it so the
disposition isn't read as stronger than it is.

---

## Part 2 — Shooter zone-routing re-check

Re-run from a clean state (killed a stale `Aspire.Dashboard` process left listening on 15033 from a
prior session, cleared `granville/samples/Rpc/logs/`).

**`dotnet run` in `Shooter.AppHost`, no flags:** starts cleanly (`Distributed application started.`),
and all four ActionServers register with **distinct zones**, exactly as WP-F-1 reported:

```
ActionServer registered successfully. Assigned zone: (0, 0)
ActionServer registered successfully. Assigned zone: (1, 0)
ActionServer registered successfully. Assigned zone: (0, 1)
ActionServer registered successfully. Assigned zone: (1, 1)
```

**But the Bot never reached the RPC handshake in the AppHost run** — it dies in
`GranvilleRpcGameClientService.RegisterWithHttpAsync` (Shooter.Client.Common:655) against the Silo's
**HTTPS** endpoint:

```
System.Net.Http.HttpRequestException: The SSL connection could not be established
 ---> System.Security.Authentication.AuthenticationException: The remote certificate is invalid
      because of errors in the certificate chain: UntrustedRoot
```

This is **not a code regression** — no fix commit touches HTTP registration, certificates, or the
handshake — but it *does* contradict WP-F-1's update-2 claim (see **N2**). To get the zone-handshake
evidence anyway, I used the sample's own documented manual-startup path over plain HTTP
(`granville/samples/Rpc/CLAUDE.md`, "Manual Startup"), which sidesteps HTTPS entirely:

- **Silo** on `http://localhost:7071` — up clean.
- **ActionServer** on `http://localhost:7072`, `Orleans__SiloUrl=http://localhost:7071` →
  `ActionServer registered successfully. Assigned zone: (0, 0)`
- **Bot** (`dotnet run -- --SiloUrl http://localhost:7071/`) → connects over real UDP/LiteNetLib and
  completes the RPC handshake. ActionServer log:
  ```
  Received handshake from client 25be0fcb41e84d8c932491dadbfd827c, protocol version 2
  Server is zone-aware (via IZoneAwareRpcServer), assigned to ZoneId: 0
  Sending handshake acknowledgment to 127.0.0.1:59067 (ConnectionId: 0) with 12 grains in manifest, ZoneId: 0
  ```
  Bot log:
  ```
  [HEALTH_MONITOR] Connected to server for zone (0,0)
  Connected to server: 0 at 127.0.0.1:12000
  Player d028d1f5-... successfully connected to server action-server-870c29d8...
  ```

**Conclusion: the D6 zone-routing path is intact and unregressed.** Zone assignment through
`IZoneAwareRpcServer` reproduces exactly as claimed, both in the four-zone AppHost constellation
(server side) and in a full client→server RPC handshake (manual startup). The only thing that no
longer reproduces is the bot's HTTPS *registration* leg under AppHost, for host-environment reasons
unrelated to any reviewed code.

---

## Part 3 — Adversarial pass on the fixes

### N1 [MEDIUM] The multiplexer fix is not in the packaged output; `9.1.2.203` now means two different things

**Disposition: FIXED.** Reproduced exactly: the `.203` package's mtime was `Jul 11 00:43`, commit
`50948e335` landed `03:23:51`, and `strings lib/net8.0/Granville.Rpc.Client.dll | grep -c
ConfigureClient` → `0`. So the local feed really was shipping the pre-fix, cannot-connect multiplexer
under the version number HEAD claimed was fixed. Bumped `GranvilleRevision` 203 → **204** with
`granville/scripts/bump-granville-version.ps1` and rebuilt the Granville Orleans assemblies, the
type-forwarding shims and the RPC packages. `.204` now carries the fix (verified by unzipping
`Granville.Rpc.Client.9.1.2.204.nupkg` and confirming `ConfigureClient` *is* present in the DLL);
`.203` is left alone. Note this rebuild also picks up the API changes made for N3/N4/N5.

`Artifacts/Release/Granville.Rpc.Client.9.1.2.203.nupkg` has an mtime of `Jul 11 00:43`. The fix
commit `50948e335` landed at `2026-07-11 03:23:51`. Unzipping the package and running `strings` over
`lib/net8.0/Granville.Rpc.Client.dll` finds **zero** occurrences of `ConfigureClient`.

So the local NuGet feed still ships the **pre-fix, cannot-connect multiplexer** — and it ships it
under the *same version number* that HEAD's source now claims. `Directory.Build.props` still says
`<GranvilleRevision>...203`. Anyone restoring `Granville.Rpc.Client 9.1.2.203` (from the local feed
now, or from anywhere that .203 was published) gets the broken multiplexer, while the repo at the
same version says it is fixed. WP-F-1's own "Package verification" section leaned on unzipping these
exact `.203` packages as evidence that the feed reflected the reviewed commit — that is no longer
true after the fix pass.

CLAUDE.md is explicit about this: *"When building new versions of nupkg packages, always bump the
revision part of the version first."* The fix pass changed shipped public API (`ConfigureClient`,
five new interface methods, `IAsyncDisposable` on a public interface) without bumping the revision
or rebuilding. Recommended: run `granville/scripts/bump-granville-version.ps1` and rebuild the RPC
packages so `.204` carries the fix and `.203` is left meaning what it always meant.

This did not affect any verification above — the tests reference the projects directly (so they
compile the fixed source), and the Shooter sample doesn't consume the multiplexer at all
(`grep -rln Multiplexer granville/samples/ --include=*.cs` → empty), so its package references being
stale is harmless *today*. It is a release-hygiene defect, not a runtime one.

### N2 [LOW] WP-F-1's "valid, trusted cert throughout" claim does not hold

**Disposition: FIXED — and the review stopped one step short of the actual bug.** The narrow claim is
confirmed: `dotnet dev-certs https --check --trust` on this host reports *"The following certificates
were found, but none of them is trusted"*, so WP-F-1's "valid, trusted cert throughout" is wrong.
That sentence is now corrected in `WP-F-1.md` (the DCP/Aspire root cause it was supporting is
untouched and still stands).

But the conclusion drawn from it — that the bot's HTTPS registration failure is a host-environment
matter "unrelated to any reviewed code" — is **not** right, and the giveaway is in the review's own
evidence: the ActionServers registered with the Silo over the *same* HTTPS endpoint and succeeded,
while only the Bot failed. The reason is that every Shooter service bypasses dev-cert validation when
`IHostEnvironment.IsDevelopment()`, and `Shooter.Bot` is a **generic host**
(`Host.CreateApplicationBuilder`), whose environment comes from `DOTNET_ENVIRONMENT` — not
`ASPNETCORE_ENVIRONMENT`, which is what `Shooter.AppHost` forwards (and only to the Silo and the
ActionServers, never to the Bot). So the Bot alone came up as `Production` under Aspire, its bypass
never activated, and it hit `UntrustedRoot` on any host whose OpenSSL trust store lacks the dev cert
— i.e. every Linux host, since `dev-certs --trust` cannot write there without root.

Fixed in `Shooter.AppHost/Program.cs` by forwarding `DOTNET_ENVIRONMENT` to the bot resources.
Re-verified with a flag-free `dotnet run` in `Shooter.AppHost`: four ActionServers on distinct zones
((0,0)/(1,0)/(0,1)/(1,1)) **and** the bot registering successfully, connecting over LiteNetLib, and
completing the zone-aware handshake — with no `SSL connection could not be established` in any log:

```
Registering bot LiteNetLibTest0 with unique ID: bf739e1c-...
[HEALTH_MONITOR] Connected to server for zone (0,0)
Player bf739e1c-... successfully connected to server action-server-77f60e34...
Granville.Rpc.RpcServer: Server is zone-aware (via IZoneAwareRpcServer), assigned to ZoneId: 1000
```

So WP-F-1's update-2 evidence (four-zone AppHost run *including* the bot's handshake) reproduces in
full again; it was blocked by a real bug in the sample, which this round found and fixed.

WP-F-1's update-2 states, while ruling out a dev-cert root cause for the DCP failure:

> **Not a dev-certificate issue**: `dotnet dev-certs https --check` already showed a valid, trusted
> cert throughout

`dotnet dev-certs https --check` **without `--trust` does not check trust** — it only checks that a
valid certificate exists. Running the real check on this host today:

```
$ dotnet dev-certs https --check --trust
The following certificates were found, but none of them is trusted: 1 certificate
    1) 050C39D1... - CN=localhost - IsHttpsDevelopmentCertificate: true
```

and `dotnet dev-certs https --trust` reports `Successfully trusted the existing HTTPS certificate.`
while `--check --trust` immediately afterwards still reports it untrusted (the usual Linux situation:
.NET's `HttpClient` validates against the OpenSSL root store, which `dev-certs` cannot write to
without root).

The DCP root-cause and Aspire version-skew fix in WP-F-1 update 2 stand on their own — that
diagnosis was independently well-evidenced (`openssl s_client -tls1_2` succeeding where TLS 1.3
failed, dcp 0.8.13 → 0.14.1). Only the *supporting* "and the cert was fine" line is unsound, and its
consequence is concrete: with the cert untrusted, the bot cannot register over HTTPS under AppHost,
so WP-F-1's claim that the four-zone AppHost run also showed the bot's handshake reporting
`ZoneId: 0` is not reproducible here. Either the host's trust state changed between then and now, or
that detail was carried over from the manual-startup run. Zone assignment itself — the D6 claim —
reproduces regardless, so nothing substantive is lost.

### N3 [LOW] Finding 2 is only partly closed: the five *untyped* `GetGrain` shapes still point at an async API that doesn't exist

**Disposition: FIXED.** Confirmed by reading the interface: all five untyped overloads route through
`GetRpcClient`, whose message promises an async API they did not have, and the guard's
`m.IsGenericMethodDefinition` filter excluded exactly those five — a guard scoped to make itself
pass. Took the fuller of the two suggested closes rather than the cheaper one: added `GetGrainAsync`
counterparts for all five untyped shapes, so the exception message is now true for every call shape,
and unscoped the reflection guard (`Shape()` now distinguishes generic from non-generic, and the
assertion covers both) so it fails if any future `GetGrain` overload is added without one.

The async untyped path is not just declared — `GetGrainAsync_UntypedTypeAndStringKeyOverload_
ConnectsAndCompletesARealCall` drives `GetGrainAsync(typeof(IHelloGrain), "untyped-player")` against
a live LiteNetLib server and completes a real round trip through the returned reference. Verified the
widened guard has teeth by commenting out one of the five new interface methods: it failed with
`GetGrain overloads with no GetGrainAsync counterpart: Type,String`.

`IRpcClientMultiplexer` declares five non-generic overloads with no async counterpart:

```csharp
IAddressable GetGrain(GrainId grainId);                              // :115
IAddressable GetGrain(GrainId grainId, GrainInterfaceType type);     // :120
IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey);      // :125
IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey);      // :130
IGrain GetGrain(Type grainInterfaceType, string grainPrimaryKey);    // :135
```

All five route through the same `GetRpcClient(serverId)`, which throws:

> "Server {id} is not connected yet. Register it with EagerConnect enabled, call EnsureConnectedAsync
> first, **or use the async grain APIs instead of the synchronous GetGrain overloads**…"

For these five shapes, that advice is still false — which is precisely the defect Finding 2 named.
The new reflection guard filters on `m.IsGenericMethodDefinition`, which excludes exactly these five,
so it passes without covering them. The test's own comment justifies the exclusion ("reflection
helpers, not the application-facing API the exception message points at"), and that is a defensible
line — `GetGrain(Type, Guid)` is an `IGrainFactory` convention shape, not what a typical app calls —
but the guard is nonetheless scoped so as to make itself pass rather than to cover the invariant the
message asserts. Cheapest honest close: keep the scope but reword the exception message so it doesn't
promise an async API to callers who don't have one, or add the five async overloads.

### N4 [LOW] `ConfigureClient` is "required" but is not enforced at registration, and is silently swallowed under `EagerConnect`

**Disposition: FIXED.** Confirmed: `RegisterServerAsync` catches into `LogWarning`, `RegisterServer`
is a fire-and-forget `Task.Run` that catches into `LogError`, so the actionable message was never the
one an eager-connect user saw — they saw "not connected yet, register it with EagerConnect enabled",
advice they had already followed. Took the reviewer's suggested placement: `ConfigureClient` is now
validated in `RpcClientMultiplexer`'s constructor, which also covers the DI entry point
(`AddRpcClientMultiplexer` falls back to `new RpcClientMultiplexerOptions()` when no options are
configured, so resolving `IRpcClientMultiplexer` without a `ConfigureClient` now throws there).
Two tests cover it: `ConstructingWithoutConfigureClient_ThrowsAnActionableError` and
`ResolvingFromDiWithoutConfigureClient_ThrowsAnActionableError`.

The connect-time check in `EnsureConnectedAsync` is kept as defence in depth, because
`RpcClientMultiplexerOptions` is mutable after construction. The remaining swallowing of *genuine*
connect failures during registration is left as-is and is intentional: a server being down at
registration time is an expected, recoverable condition, unlike a misconfiguration that can never
succeed.

The null-check lives in `EnsureConnectedAsync`, i.e. at first *connect*, not at registration. Both
registration paths swallow the resulting exception:

- `RegisterServerAsync` (`RpcClientMultiplexer.cs:83-86`) — `catch { _logger.LogWarning(...) }`
- `RegisterServer` (`:493-503`) — fire-and-forget `Task.Run`, `catch { _logger.LogError(...) }`

So a user who sets `EagerConnect = true` and forgets `ConfigureClient` gets a log line they may never
read, and then, on their first `GetGrain`, the message:

> "Server s1 is not connected yet. **Register it with EagerConnect enabled**, call EnsureConnectedAsync
> first, or use the async grain APIs…"

— telling them to do the thing they already did. The actionable `ConfigureClient` message the fix
added is never the one they see. Since `ConfigureClient` is documented as *required*, the natural
place to check it is `RpcClientMultiplexer`'s constructor (or `AddRpcClientMultiplexer`), where it
fails loudly at startup instead of as a warning-shaped log during registration.

### N5 [INFO] Two residual smells in the touched file, both pre-existing but now load-bearing

**Disposition: FIXED (both).** Took removal over a comment for the dead field, and documentation for
the host cost.

- The dead `RpcClientConnection._serviceProvider` is gone. Removing it exposed a second, larger piece
  of the same dead seam: the multiplexer's `IServiceProvider` existed *only* to be passed to
  `RpcClientConnection`, so it was dead too. **`RpcClientMultiplexer`'s public constructor therefore
  no longer takes an `IServiceProvider`** — a breaking API change, taken deliberately: the type it
  breaks is one that could never connect in any shipped package (`.203` and earlier), has no
  consumers in this repository, and is being re-published as `.204` in this same pass. The class
  remark now states positively that the consuming application's container is not consulted, which is
  the actual design (an app hosting the multiplexer need not have an RPC client registered at all).
- The per-connection generic-host cost is documented in a `<remarks>` on `RpcClientConnection`:
  N servers means N complete hosts, each with its own container, configuration, serializer and
  logging, with `ConfigureClient` re-invoked per host. Left as-is behaviourally — it is the current
  cost of per-server transport isolation — but it is now stated at the point of definition rather
  than only in a review file, and named as the thing to revisit if multiplexer startup or memory
  becomes a concern.

- `RpcClientConnection._serviceProvider` is now **genuinely dead**: assigned, null-checked, never
  read. The disposition explicitly kept it as "the natural seam for future per-connection service
  reuse", which is a fair call, but as of today it is an unused field in a class whose whole job is
  building a *separate* container. Worth a comment saying so, or removal.
- Each connection still builds a full `Host.CreateDefaultBuilder()` generic host — its own DI
  container, its own configuration sources (appsettings.json + environment from the *consuming*
  app's working directory), its own serializer, its own logging. Before the fix this never got far
  enough to matter because no connection ever succeeded. Now that they do, an N-zone client spins up
  N complete hosts, and `ConfigureClient` is re-invoked per host to re-register the transport and
  serializer assemblies each time. That is a plausible source of memory/startup cost in exactly the
  multi-server game scenario the multiplexer docs pitch. Not a bug; flagging as the next thing worth
  looking at in this file.

---

## Verdict

The fix pass is honest. Every "fixed" disposition is backed by a test I confirmed fails on pre-fix
code for the right reason, the one "no action" disposition is correct, and nothing was quietly
deferred. No regression was introduced: the full `test/Rpc` suite is green at 125/1/0, the D6
de-Shooter claim still holds, and the Shooter zone-routing path — the thing D6 actually changed —
reproduces end to end, both as four distinct zone assignments across a live four-ActionServer AppHost
constellation and as a real client→server RPC handshake reporting
`Server is zone-aware (via IZoneAwareRpcServer), assigned to ZoneId: 0`.

The one thing that needs action is **N1**: the fixed multiplexer exists only in source. The local
feed still ships the pre-fix, cannot-connect build under the identical version number `9.1.2.203`,
so the HIGH finding the fix pass closed is still, as far as any package consumer is concerned, open.
Bump the revision and rebuild the RPC packages. N3–N5 are small residuals worth a follow-up but
nothing that blocks.

---

## Round-2 fix pass — what changed (2026-07-11)

All five findings closed; see the dispositions table at the top of this file for the per-finding
detail. Summary of the work:

- **N1** — revision bumped `203` → `204`, all Granville Orleans / shim / RPC packages rebuilt.
  `Granville.Rpc.Client.9.1.2.204.nupkg`'s DLL now contains `ConfigureClient` and the `GetGrainAsync`
  overloads; `GranvilleSamples.sln` builds against `.204` with 0 warnings / 0 errors.
- **N2** — the dev-cert claim in `WP-F-1.md` is corrected, **and** the failure it caused turned out to
  be a real bug rather than host environment: `Shooter.AppHost` never gave the generic-host Bot a
  `DOTNET_ENVIRONMENT`, so its dev-cert bypass never activated. Fixed; the bot leg of WP-F-1's
  AppHost evidence reproduces again.
- **N3** — `GetGrainAsync` added for the five untyped `GetGrain` shapes; the reflection guard is
  unscoped so it covers every call shape.
- **N4** — `ConfigureClient` validated in the constructor, so it fails at DI resolution instead of
  being swallowed into a log line by the eager-connect paths.
- **N5** — dead `IServiceProvider` removed (a **breaking change** to `RpcClientMultiplexer`'s public
  constructor, taken deliberately — see N5); per-connection host cost documented on the type.
- Also closed the WP-F-2 caveat on WP-F-1 Finding 6: `DisposeAsync` now has a behavioural test, not
  just teardown usage.

**Verification.** `test/Rpc`: **128 passed, 1 skipped, 0 failed** (Release, `DOTNET_ROLL_FORWARD=Major`;
up from 125 — three net-new tests). The three new guards were each confirmed to *fail* against pre-fix
behaviour by surgical reversion, so none of them passes vacuously. The untyped async path is driven
end to end against a live LiteNetLib server. A flag-free `dotnet run` in `Shooter.AppHost` produced
four distinct zones and a successful bot registration + zone-aware handshake, with no SSL error
anywhere in the logs.

**Left for the human spec conversation** (nothing here was silently deferred — these are judgement
calls above the pay grade of a fix pass):

- The per-connection generic host (N5, second bullet) is documented, not changed. Whether the
  multiplexer should share one host/serializer across servers is a design question with real
  trade-offs (transport isolation vs. N-fold startup cost) and is the obvious next thing to look at
  in this file.
- `RpcClientMultiplexer` still has **no consumers in this repository** — the Shooter sample does not
  use it. It is now tested and functional, but nothing dogfoods it. That is worth deciding on
  explicitly: either the sample should use it (which would exercise it under real multi-zone load) or
  the docs should be honest that it is a supported-but-unexercised feature.
- `src/Rpc/docs/multiplexer/{ARCHITECTURE,INTEGRATION-GUIDE}.md` still contain design-sketch snippets
  that do not match the real API (e.g. `new RpcClientMultiplexer(options => ...)`, a
  `GetGrainAsync<T>(key, context)` overload that has never existed). Out of scope for these findings,
  but they will mislead the same way the `ShooterZoneDetectionStrategy` snippets did (WP-F-1
  Finding 4).
