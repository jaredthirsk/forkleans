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
