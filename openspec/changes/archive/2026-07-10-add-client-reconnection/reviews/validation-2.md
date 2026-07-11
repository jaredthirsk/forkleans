Fix commits: 75097ddf8..bb9d5cf9c

# Adversarial re-validation — `add-client-reconnection` (validation-2)

> **Round-2 fix-pass dispositions (2026-07-11, Fable 5 session).** Every finding was
> independently re-verified before any change: V2-1 and V2-2 reproduced exactly as reported
> (the reviewer's four test files ran against HEAD: 6 pass / 2 fail, the two failures being
> V2-1 and V2-2); V2-3, V2-4 and V2-5 were confirmed by tracing the cited code. All five are
> **fixed** — none disputed. The reviewer's four test files are committed, with the V2-1/V2-2
> tests tightened to pin the new typed contracts, plus one new shutdown-token probe and one
> new zone-refresh unit test. Full `Orleans.Rpc.Tests` suite after the fixes: **120 passed /
> 0 failed / 1 pre-existing intentional skip** (Ruffles); `Orleans.Rpc.Security.Tests` 12/12.
> No upstream Orleans files touched. Summary (details inline at each finding):
>
> | Finding | Disposition |
> |---|---|
> | V2-1 | **Fixed** — `c3c77764f` (zone-targeted requests throw new `RpcZoneUnavailableException` when no server maps the zone; spec requirement added) |
> | V2-2 | **Fixed** — `e9db16ea3` (rejected/dropped connect faults the connect wait with a typed exception carrying endpoint + disconnect reason) |
> | V2-3 | **Fixed** — `5a01a3298` (per-server FIFO event delivery; guarded transitions enqueue under the entry lock, so event order always matches transition order) |
> | V2-4 | **Fixed** — `6f1d3f628` (`StopAsync` token flows into the bounded wait; loop tokens linked to a client-wide stopping CTS close the missed-cancellation window) |
> | V2-5 | **Fixed** — `bb9d5cf9c` (dead `zoneId` parameter dropped; cross-server claims in a handshake ack are ignored — a server is authoritative only for itself) |
>
> The loss-during-attempt test this review contributed is committed as `75097ddf8`.
> ROADMAP 1.3b updated: the multi-server zone-retention coverage gap is closed; M5/M6 remain
> deferred there (M6's note now records that V2-3 fixed the event-order inversion at the
> source, leaving the generation counter as the subscriber-side staleness signal).

**Reviewer:** fresh adversarial code review, 2026-07-10
**Change:** `openspec/changes/archive/2026-07-10-add-client-reconnection/`
(published spec at `openspec/specs/rpc-client-resilience/spec.md`)
**Reviewing:** the validation-1 fix pass — commits `e1dd8ef82..d6c2eddff` (the range named in the
`Fix commits:` marker at the top of `validation-1.md`), plus `edb08c9a1` (dispositions doc).

| Commit | Subject |
|---|---|
| `e1dd8ef82` | fix(rpc): reconnection state-machine edges and shutdown sync (H1, H2, M1, M2, L3, L5) |
| `fefca984e` | fix(rpc): prune stale zone mappings on handshake refresh (M4, L2) |
| `106a89bcd` | fix(rpc): validate client/reconnection options at startup (M3) |
| `d6c2eddff` | docs(rpc): resilience spec/guide corrections and deferral tracking (H3, L1, L6, M5, M6) |
| `edb08c9a1` | docs(openspec): validation-1 dispositions |

---

## Verdict

**All sixteen validation-1 dispositions verify.** Every item claimed *fixed* changes the behavior it
claims to change, and every one of them fails on the pre-fix commit; every item claimed *rejected or
deferred* is honestly reasoned and genuinely tracked. The fix pass introduced **no regressions** that
this review could find, and it did not oversell itself — where it said "no test, verified by
construction" (H1b, L3), I independently tried to build the test and largely agree with why it could
not be built.

The fresh chaos round did surface **one new confirmed defect of real consequence** and **three minor
ones**:

- **V2-1 (Medium–High, confirmed by test).** Once a server transitions to `Failed`, a request
  targeting *its* zone is **silently executed by a different zone's server**. This is the same
  misrouting M4 fixed for the reconnect window, reappearing in the post-`Failed` window.
- **V2-2 (Low, confirmed by test).** A server that *rejects* the transport connection makes
  `LiteNetLibClientTransport.ConnectAsync` log "Successfully connected" and return successfully; the
  attempt then fails one step later with an untyped `InvalidOperationException("Not connected to
  server.")`.
- **V2-3 (Low, by inspection).** The `Connected` event is raised outside the entry lock that sets the
  state, so a loss landing in that gap can deliver `Connected → Reconnecting` *before*
  `Reconnecting → Connected`, producing a spurious `Connected(IsReconnection = true)` that a
  re-registration handler will act on.
- **V2-4 (Low, by inspection).** `StopAsync`'s new bounded wait ignores the `CancellationToken` it was
  given, and a narrow window lets a reconnect loop miss `CancelReconnectLoops()`, capping shutdown at
  the 10 s backstop.

---

## Verification performed

**Environment note.** The test project targets `net8.0` and this machine has only .NET 10 runtimes, so
every run used `DOTNET_ROLL_FORWARD=Major`; `Host.CreateDefaultBuilder`'s config file-watchers exhaust
the inotify instance limit under xUnit's parallelism, so runs also used
`DOTNET_USE_POLLING_FILE_WATCHER=1`. Neither affects the code under test.

- **Build:** `Orleans.Rpc.Tests` — 0 errors (175 pre-existing nullable warnings, all in
  `Orleans.Rpc.Transport.Ruffles`).
- **Shipped suite at HEAD, run three times:** **110 passed / 0 failed / 1 skipped** every time. The
  H2 flake (`ReconnectionTests.Exhausted_Attempts_Transition_To_Failed_And_Clean_Up`, which
  validation-1 saw fail 1 of 2 full-suite runs) did not recur in 3/3 runs. The skip is the
  pre-existing `Ruffles_Many_Concurrent_Clients_...`.
- **`Orleans.Rpc.Security.Tests`:** 12/12 pass.
- **Pre-fix reproduction:** a git worktree at `5ccc9d475` (the validation-1 review commit — the last
  commit before any fix) with the fix pass's test files dropped in, so every "the test fails on the
  pre-fix commit" claim was executed, not assumed.
- **Eight new tests written for this review** (see *New tests* below): 6 pass, 2 fail — the two
  failures are V2-1 and V2-2. Full suite with them: **116 passed / 2 failed / 1 skipped**.

---

## Disposition-by-disposition verification

### H1(a) — half-open peer stalls every attempt for a hard-coded 30 s → **FIXED, verified**

`ReconnectionAdversarialTests.Reconnect_Attempt_Against_Half_Open_Server_Is_Bounded_By_ConnectionTimeoutMs`
run against the pre-fix worktree:

```
Failed  Reconnect_Attempt_Against_Half_Open_Server_Is_Bounded_By_ConnectionTimeoutMs [33 s]
  Reconnect attempt against a half-open server took 33.0s to fail.
  ConnectionTimeoutMs=2000 and InitialDelayMs=3000 budget 10.0s.
  [event] server-127.0.0.1:11721 Connected->Reconnecting                 03:28:29.103
  [event] server-127.0.0.1:11721 Reconnecting->Reconnecting (attempt 1)  03:29:02.114   <-- +33.0s
```

It passes at HEAD. The handshake wait is now `handshakeCts.CancelAfter(_clientOptions.ConnectionTimeoutMs)`
(`OutsideRpcClient.cs:518`), the default is unchanged at 30 000 ms, and both the spec and the
`ConnectionTimeoutMs` XML doc now state that each attempt phase is bounded by it. Correct.

### H1(b) — a loss between handshake-ack and the `Connected` transition wedges the client → **FIXED; half of it now has a test, and I corroborate why the other half doesn't**

The fix pass shipped this with no test, arguing the race "cannot be staged deterministically from the
public surface without a fault-injection seam". I set out to disprove that and got a split result.

**The loss-routing half is now testable, and I wrote the test.** The essential mechanism the fix adds
is that `HandleConnectionLossAsync` (`:927-941`) no longer drops a loss observed in state
`Connecting`/`Reconnecting`: it faults the pending handshake completion source and sets
`LossDuringConnect`. That is stageable — a peer that accepts the attempt's transport connection, takes
delivery of the RPC handshake, and then drops the connection without acknowledging it. New test
`ReconnectionLossDuringAttemptTests.Loss_During_A_Reconnect_Attempt_Fails_That_Attempt_Instead_Of_Waiting_Out_The_Handshake`:

| | attempt 1 fails after | with |
|---|---|---|
| pre-fix (`5ccc9d475`) | **30.51 s** | `TimeoutException` |
| HEAD | **0.52 s** (3 runs, identical) | `RpcConnectionLostException` |

0.52 s is the 500 ms backoff plus ~20 ms. The test sets `ConnectionTimeoutMs = 8000`, so a pass
*cannot* be explained by the H1(a) bound alone — the loss is genuinely faulting the pending handshake
wait. This is the spec sentence the fix pass added ("A transport-level loss observed while an attempt
is in flight SHALL fail that attempt rather than being ignored") and it had no coverage; it does now.

**The wedge sub-case genuinely resists staging — I agree with the fix pass.** To hit it, the loss
handler's state check must run *after* `HandleHandshakeAck` completes the handshake TCS but *before*
`ConnectToServerCoreAsync` takes the entry lock. I built a LiteNetLib man-in-the-middle proxy
(`AckThenKillProxy`) that relays the server's real 26 KB handshake ack to the client and then kills the
client's transport after a tunable delay, and swept the delay 0/2/4/6/8/10 ms against the pre-fix tree.
Every run landed in one of two regimes, neither of which is the wedge:

- *ack dropped in flight* (LiteNetLib's shutdown packet preempts the queued reliable fragments) → the
  attempt stalls 30.3 s. That is H1(a), already covered.
- *ack delivered* → the connect path's continuation reaches the lock and sets `Connected` before the
  loss handler's `Task.Run` gets scheduled, so the loss is handled from the `Connected` state and the
  client recovers normally — **on pre-fix as well as at HEAD**.

The second regime is structural, and it is the useful finding here: from the ack packet, the loss
handler's path to the state check (parse disconnect → `OnPeerDisconnected` → `ConnectionClosed` →
`OnConnectionClosed` → `Task.Run` → thread pool → `HandleConnectionLossAsync`) is strictly longer than
the connect path's (resume the `RunContinuationsAsynchronously` continuation → take the lock). The
wedge is only reachable if `MultiServerManifestProvider.UpdateFromServerAsync` actually yields, which
frees LiteNetLib's receive thread *before* the TCS is completed — exactly the mechanism validation-1
described. So the defect is real, the fix is right, and its practical reachability is low. **The
lock-ordering argument in the disposition holds** (I traced both interleavings against
`OutsideRpcClient.cs:542-559` and `:925-963`; whichever side takes the entry lock first, the outcome is
correct). Accepting "verified by construction" here is reasonable. The proxy source is preserved at
`scratchpad/ReconnectionAckRaceTests.cs` in case a future fault-injection seam makes it useful.

### H2 — `Failed` announced before the cleanup it promises → **FIXED, verified, both paths**

Pre-fix, `ReconnectionAdversarialTests.Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces`
fails exactly as reported ("the call was rejected by the fail-fast path with
`RpcConnectionLostException`"); it passes at HEAD.

The disposition claims cleanup now precedes the event **"in both paths"**, but the shipped test only
exercises the attempts-exhausted path. I covered the other one — `HandleConnectionLossAsync`'s
reconnection-disabled early return (`:1006-1015`) — with
`FreshChaosProbes.Reconnection_Disabled_Failed_Event_Is_Not_Raised_Before_Its_Cleanup`. It passes: the
grain call issued from inside the `Failed` handler throws `InvalidOperationException`, i.e. the
connection was already removed. Both paths are correct.

The reordering is also safe for racing requests, as claimed: the state is set to `Failed` under the
entry lock *before* cleanup (`:1094-1102` and `:961`), so a request that arrives while cleanup is in
flight still fails fast with the typed exception via `ThrowIfConnectionNotUsable`.

The flakiness is gone: 3/3 clean full-suite runs.

### H3 — async-enumerable requirement implemented on unreachable code → **DEFERRED, verified**

`grep -rn InvokeAsyncEnumerableMethodAsync --include=*.cs .` returns exactly one hit — the definition at
`RpcGrainReference.cs:52`. Zero callers; the claim holds. The requirement is struck from the published
spec (it is absent from `openspec/specs/rpc-client-resilience/spec.md`), and ROADMAP 1.8 names the
follow-up work explicitly: restore the requirement, fix the `CreateStream`-after-send registration
race, and close L4's gaps. Properly tracked.

### M1 — deliberate shutdown raises state events after `Closed` → **FIXED, verified**

Pre-fix, `Stop_While_Reconnect_Attempt_In_Flight_Raises_No_State_Events_After_Closed` fails with
`server-127.0.0.1:11721 Reconnecting->Reconnecting (attempt 1)` after `StopAsync`; it passes at HEAD.
All three layers of the fix are present: the loop's silent return under `_stopping`/cancellation
(`:1078-1081`), `LiteNetLibClientTransport.ConnectAsync` preserving caller cancellation as
`OperationCanceledException` (`:109-117`), and the `NetManager` held in a local across the connect so
a concurrent `StopAsync` nulling `_netManager` cannot NRE the cleanup (`:75`, `:115`, `:120`).

### M2 — `StopAsync` never awaits the reconnect loop → **FIXED, verified, and it does not stall shutdown**

`_lossHandlingTasks` retains each loss/loop task per server and composes rather than overwrites
(`:897-902`), and both `StopAsync` (`:288`) and `Dispose` (`:1539`) await the set with a 10 s backstop
*before* `DisconnectAllAsync`. My concern was that the new wait would become a shutdown stall, so I
measured it — `ShutdownLatencyProbes`, both passing:

| scenario | elapsed |
|---|---|
| `StopAsync` while the loop sleeps in a 30 s backoff | **1 ms** |
| `Dispose` (no `StopAsync`) with an attempt parked against a silent blackhole | **9 ms** |

No stall. See V2-4 for the residual window I could not trigger.

### M3 — `RpcReconnectionOptions` constraints unenforced → **FIXED, verified end to end**

I verified the validator actually runs in the real host path, not just in isolation. A client built with
`JitterFactor = 1.5`, `BackoffMultiplier = -2.0`, `InitialDelayMs = -5`, `MaxAttempts = 0` constructs
**successfully** on the pre-fix tree and **throws** at HEAD:

```
HEAD:  System.ArgumentNullException / OrleansConfigurationException raised from
       RpcClusterClient's IConfigurationValidator pipeline
```

`RpcClientOptionsValidator` is registered as `IConfigurationValidator`
(`DefaultRpcClientServices.cs:249`) and `RpcClusterClient`'s constructor runs the pipeline
(`RpcClusterClient.cs:36 → :219-225`). The validation matrix in the validator matches the spec's new
"Reconnection Options Are Validated at Startup" requirement, and `!(x >= 1.0)` / `!(x >= 0.0 && x < 1.0)`
correctly reject NaN. The NaN saturation in `ComputeReconnectDelay` (`:1124`) is unit-tested across
attempts 1..`int.MaxValue`.

### M4 — zone mappings refreshed additively, stale zones never pruned → **FIXED, verified end to end**

The fix pass added unit tests but flagged the multi-server end-to-end case as an open gap. I closed it.
`ZoneRetentionTests.Server_Restarting_Into_A_Different_Zone_Has_Its_Stale_Zone_Pruned` stands up two
real zone-aware servers, restarts the zone-1 server so that it comes back owning **zone 3**, and reads
the live zone→server table out of the client's `RpcConnectionManager`:

```
[zones] before restart:              1->server-127.0.0.1:11811, 2->server-127.0.0.1:11812
[zones] after restart into zone 3:   2->server-127.0.0.1:11812, 3->server-127.0.0.1:11811
```

Zone 1 pruned, zone 3 mapped, the other server untouched. `HandleHandshakeAck` calls
`RefreshServerZoneMappings` (`:768`) for both initial and reconnect acks, and the old
`AddConnectionAsync(serverId, GetConnection(serverId), zoneId)` round-trip is gone. Correct.

I also confirmed the spec scenario the requirement exists for —
`Zone_Targeted_Request_During_Outage_Fails_Fast_Instead_Of_Hitting_The_Other_Zones_Server` passes: while
zone 1's server is `Reconnecting`, a zone-1 request throws `RpcConnectionLostException` and is *not*
routed to the zone-2 server, while zone-2 traffic keeps working. That requirement had **zero** coverage
before this review (there were no zone tests anywhere in `test/Rpc/`). **But see V2-1: the same
guarantee evaporates the moment the connection reaches `Failed`.**

### M5 — `Failed` is terminal, no public recovery path → **DEFERRED, verified tracked**

ROADMAP 1.3b carries it with a concrete shape (`ReconnectAsync(serverId[, endpoint])` or documenting
`MaxAttempts = -1`), including the server-port-change case. The reasoning holds: the spec never
promised recovery from `Failed`, so this is API design, not a defect in shipped behavior.

### M6 — no connection generation for re-registration races → **DEFERRED, verified tracked**

ROADMAP 1.3b carries it and correctly notes 1.9's observer support will want the same concept. Reasoning
holds.

### L1 — "handlers run on background threads" is false → **FIXED, verified**

The claim is corrected in all four places: the spec ("invoked synchronously from framework threads …
including … the thread running `StartAsync`"), `CONNECTION-RESILIENCE.md:47`,
`IRpcClient.cs:28`, and `RpcConnectionStateChangedEventArgs.cs:11`. Treating the doc as the bug rather
than the behavior is the right call — the inline invocation is what makes the
`Connected(IsReconnection)` ordering guarantee cheap.

### L2 — null connection can be stored → **FIXED, verified**

Pre-fix, `AddConnectionAsync(serverId, null, zoneId)` is accepted and then NREs — and it turns out the
blast radius was slightly wider than reported: it NREs in `GetConnectionForRequest` **and** in
`RpcConnectionManager.Dispose()`. At HEAD the call throws `ArgumentNullException` immediately
(`RpcConnectionManager.cs:45-50`), and the hazardous call site no longer exists.

### L3 — unobserved faulted task in the loss/send race → **FIXED (by construction), audit confirms coverage**

The fix pass declined to test this ("requires winning a narrow race and then forcing finalization").
That is right, so I audited the covering claim instead. Every path that abandons a *registered*
completion source by throwing a competing exception now calls `ObserveAbandonedRequest`, and there are
exactly five of them: `SendRequestAttemptAsync`'s post-registration re-check (`:1277`), its
`OperationCanceledException` catch (`:1317`) and generic catch (`:1328`); and
`SendRequestAsync(RpcMessage)`'s `OperationCanceledException` catch (`:1428`) and generic catch
(`:1435`). No abandonment site is missed. The `OnlyOnFaulted | ExecuteSynchronously` continuation
observes the exception whether the sweep's `TrySetException` lands before or after the attach. Sound.

### L4 — `SendRequestAsync(RpcMessage)` lacks the hardening → **DEFERRED, verified tracked**

Named explicitly in ROADMAP 1.8 alongside H3 (post-registration state re-check, typed-exception
translation, non-arbitrary connection choice for `RpcAsyncEnumerableCancel`). The path remains
unreachable, so deferring is right.

### L5 — disposed `RpcConnection` stays registered → **FIXED, verified**

Pre-fix, `RpcConnection.SendAsync` on a disposed connection throws `ObjectDisposedException`; at HEAD it
throws `RpcConnectionLostException` carrying the serverId and endpoint (`RpcConnection.cs:59-68`).

### L6 — documentation drift → **FIXED, verified**

`CONNECTION-RESILIENCE.md:148` points at the archive path, and the "Test coverage" section (`:151`) now
itemizes what each suite actually verifies and lists the known gaps with a pointer to ROADMAP 1.3b.

---

## New findings

### V2-1 — After `Failed`, a zone-targeted request is silently executed by a different zone's server — CONFIRMED by test

**Severity: Medium–High.** This is M4's defect class, moved from the reconnect window to the
post-`Failed` window, and it is reachable in exactly the topology Granville RPC exists to serve.

The spec says that on transition to `Failed`, the connection's "mappings and manifest entry SHALL be
removed", and `CleanupAbandonedConnectionAsync` → `RemoveConnectionAsync` does exactly that
(`RpcConnectionManager.cs:264-273`). But nothing says what happens to that zone's traffic afterwards,
and `GetConnectionForRequest` answers the question badly: the zone lookup misses, it logs a warning,
and then it falls through to

```csharp
var firstConnection = _connections.Values.FirstOrDefault(c => c.IsAvailable)
                      ?? _connections.Values.FirstOrDefault();          // RpcConnectionManager.cs:240-241
```

— an arbitrary *other* server, which executes the request. The `IsAvailable` placeholder machinery that
makes the retention requirement work during `Reconnecting` is gone, because the placeholder itself is
gone.

`ZoneRetentionTests.Zone_Targeted_Request_After_Failed_Does_Not_Silently_Land_On_The_Other_Zones_Server`
(two zone-aware servers owning zones 1 and 2; zone-1's server is killed and allowed to exhaust its
attempts):

```
[event]  server-127.0.0.1:11811 Reconnecting->Failed (attempt 2)
[result] zone-1 call after Failed: result=after-failed, exception=<none>
```

The zone-1 request **succeeded** — on the zone-2 server. No exception, no error, nothing in the caller's
face. In the Shooter topology that means a request for one zone's world state is answered by a server
simulating a different zone.

Note the same fallback fires for *any* zone that has no mapping, not only a `Failed` one — an explicit
`TargetZoneId` for an unmapped zone takes the same path (`:200-213`). The single-server case is
accidentally safe only because `EnsureConnected()` throws when the connection set is empty; add a second
server and the guard evaporates.

Fix direction: when a zone was explicitly requested (via `TargetZoneId` or a zone-detection strategy)
and no server maps to it, fail with a typed error rather than silently choosing a server. The
first-available fallback is right for zone-agnostic requests and wrong for zone-targeted ones; today
they share a code path. This is a spec question as much as a code one — the resilience spec should say
what `Failed` means for that server's zone traffic.

> **Disposition: FIXED** (`c3c77764f`), implemented as the finding's fix direction suggests.
> Verified first: the test failed at HEAD exactly as reported (`result=after-failed,
> exception=<none>`). `GetConnectionForRequest` now throws the new
> `RpcZoneUnavailableException` (carrying the zone id) whenever a zone-targeted request —
> explicit `TargetZoneId` or a zone resolved by the detection strategy — has no mapped
> server; the first-available fallback is reachable only by zone-agnostic requests, so the
> unmapped-zone variant the finding notes is closed too. The spec question is answered with a
> new requirement, "Zone-Targeted Requests Never Fall Back Across Zones" (scenarios: after
> `Failed`, and never-announced zone), making the outage story total: `Reconnecting` → typed
> fail-fast via the retained placeholder; mapping removed → typed zone-unavailable. The
> reviewer's test now passes and is tightened to pin the exception type and zone id; guide
> updated.

### V2-2 — A rejected transport connect returns as *success* — CONFIRMED by test

**Severity: Low** (the attempt still fails; the damage is diagnostic).

`LiteNetLibClientTransport.ConnectAsync` awaits a `TaskCompletionSource<bool>` and **discards the
result**:

```csharp
await _connectionTcs.Task.WaitAsync(cts.Token);
_logger.LogInformation("Successfully connected to RPC server at {Endpoint}", remoteEndpoint);   // :106-107
```

but `OnPeerDisconnected` completes that same source with `false` (`:205`). So when a peer rejects the
connection request — a connect-key or version mismatch after a rolling upgrade, or any server that
drops the session during connect — `ConnectAsync` logs *"Successfully connected"* and returns normally.
The failure only surfaces one step later, when `SendHandshake` finds no peer and the transport throws
`InvalidOperationException("Not connected to server.")`.

`FreshChaosProbes.Reconnect_Attempt_Against_A_Rejecting_Server_Reports_A_Sane_Error` (a LiteNetLib peer
that rejects every connection request on the server's port):

```
[event]  server-127.0.0.1:11831 Reconnecting->Reconnecting (attempt 1)
[result] attempt reported InvalidOperationException: Not connected to server.
```

So `RpcConnectionStateChangedEventArgs.Exception` — the thing the spec designates as how a subscriber
learns *why* an attempt failed — carries an untyped, misleading exception for a whole class of server
rejections, and the log says the opposite of the truth. Given that the fix pass spent L5 and H1
specifically on making these paths surface typed, truthful exceptions, this is the same job left
undone one layer down. Fix: check the `bool` (`if (!await _connectionTcs.Task...) throw new
RpcConnectionLostException(...)`), or complete the TCS exceptionally from `OnPeerDisconnected`.

> **Disposition: FIXED** (`e9db16ea3`), using both suggested mechanisms. Verified first: the
> test failed at HEAD exactly as reported (`InvalidOperationException: Not connected to
> server.`). `OnPeerDisconnected` now faults a still-pending connect wait with
> `RpcConnectionLostException` carrying the endpoint and LiteNetLib's `DisconnectInfo.Reason`
> (a no-op after a completed connect); `ConnectAsync` also guards the boolean result as a
> belt-and-braces and stops the `NetManager` on any connect failure, matching the
> cancellation paths. One honest limitation: the exception's `ServerId` is `null` at this
> layer — the transport does not know the logical server id — but the endpoint and reason are
> carried, the log no longer claims success, and the loss handler's own typed fault (which
> does carry the server id) races alongside. The reviewer's test now passes and is tightened
> to pin the exception type.

### V2-3 — The `Connected` event is raised outside the lock that sets the state

**Severity: Low.** Not reproduced; by inspection.

The H1(b) fix makes the `Connected` transition atomic under the entry lock (`:543-556`) — but the event
is raised *after* the lock is released (`:558`). A loss that lands in that gap acquires the lock, sees
`Connected`, and takes the normal loss path, raising `Connected → Reconnecting` **before** the connect
path raises `Reconnecting → Connected`. Subscribers then see a `Connected(IsReconnection = true)` for a
connection that is already `Reconnecting` on a dead transport, and — per the spec's own re-registration
contract — will fire re-registration grain calls from that handler, which fail with
`RpcConnectionLostException`. When the loop later reconnects for real, a *second*
`Connected(IsReconnection = true)` fires and re-registration runs again.

This shape predates the fix (`TransitionState` has always raised outside the lock), and I could not
reproduce it — the window is a few instructions wide. But the H1(b) disposition reasons explicitly about
this lock and its "whichever takes the lock first, the outcome is correct" argument covers the *state*,
not the *event order*. Worth closing when M6's connection-generation work lands, since a generation
counter is what lets a subscriber discard the spurious event.

> **Disposition: FIXED** (`5a01a3298`) — at the source, rather than deferred to M6, because a
> generation counter only lets subscribers *detect* the inverted delivery; it does not stop
> the framework from delivering `Connected → Reconnecting` before `Reconnecting → Connected`.
> State-change events now flow through a per-server FIFO queue: guarded transitions (the
> `Connected` transition and the loss handler's `Reconnecting` transition) enqueue their
> event while still holding the entry lock that decides the transition — so a loss handler
> cannot even observe the `Connected` state before the `Connected` event is queued ahead of
> it — and a single drainer at a time delivers FIFO with no lock held. The deliberately late
> events (`Failed` after its cleanup, validation-1 H2) keep their positions; handlers still
> run synchronously on framework threads. Fixed by construction, consistent with this
> review's own finding that the window cannot be staged (its `AckThenKillProxy` never landed
> in it): no dedicated test, and the ordering-sensitive adversarial suites (M1 no-events-
> after-Closed, H2 cleanup-before-Failed) plus the full 120-test suite stay green. M6's
> generation counter remains tracked in ROADMAP 1.3b as the complementary subscriber-side
> staleness signal.

### V2-4 — `StopAsync`'s bounded wait ignores its cancellation token, and a narrow window can make it wait

**Severity: Low.** Not reproduced; by inspection. Measured shutdown latency is 1–9 ms (see M2).

Two small things in the M2 fix:

1. `StopAsync(CancellationToken cancellationToken)` calls
   `WaitForLossHandlingTasksAsync(TimeSpan.FromSeconds(10))` (`:288`) and never passes
   `cancellationToken` into it. A host whose shutdown timeout is shorter than 10 s cannot cut the wait
   short. `Dispose()` blocks on the same wait synchronously (`:1539`).
2. `HandleConnectionLossAsync` reads `_stopping` on entry (`:917`) but registers `entry.ReconnectCts`
   later, under the lock (`:956-957`). A `StopAsync` that sets `_stopping` and runs
   `CancelReconnectLoops()` in between finds `ReconnectCts` still `null` and cancels nothing, so the
   loop's `Task.Delay(ComputeReconnectDelay(...), cancellationToken)` (`:1047`) sleeps out its full
   backoff — up to `MaxDelayMs` (default 30 000 ms) — before its post-delay `if (_stopping) return`
   (`:1054`) fires. `StopAsync` then blocks on the 10 s backstop and logs the timeout warning.

Neither is dangerous (no event is raised, nothing leaks), but the fix is cheap: give the client a
process-wide "stopping" `CancellationTokenSource`, link the loop token to it, and flow `StopAsync`'s
token into the wait.

> **Disposition: FIXED** (`6f1d3f628`), exactly as suggested. (1) `StopAsync`'s token now
> flows into `WaitForLossHandlingTasksAsync`; cancellation cuts the wait short and shutdown
> proceeds (the wait exists for ordering, not correctness). New probe in
> `ShutdownLatencyProbes`: `StopAsync` with a pre-cancelled token returns promptly, throws
> nothing, and still reaches `Closed`. (2) Reconnect-loop token sources are now created
> linked to a client-wide stopping CTS that `StopAsync`/`Dispose` cancel — a source created
> after the stop signal is born cancelled, so the narrow window (stop landing between the
> loss handler's `_stopping` check and its token-source registration) is closed by
> construction; the interleaving itself is not stageable, same as this review found. The
> `CancelReconnectLoops` sweep and the now write-only `ConnectionStateEntry.ReconnectCts`
> field are gone. `Dispose()` still blocks on the same wait with no token, unchanged — it has
> no caller-provided budget to honor.

### V2-5 — Informational

- `RpcConnectionManager.AddConnectionAsync`'s `zoneId` parameter is now **dead**: after the M4
  rewiring, the only caller is `OutsideRpcClient.cs:480`, which passes no zone. Its non-pruning
  insert-only semantics are exactly the trap M4 was about, left lying around for the next caller.
  Consider dropping the parameter.
- `RefreshServerZoneMappings` applies *other* servers' mappings from one server's ack additively
  (`UpdateZoneMappings(zoneToServerMapping)`, `RpcConnectionManager.cs:155`) and never prunes those.
  This contradicts its own stated principle ("a server is only authoritative for itself") — server S
  can re-point zone Z at server T, and nothing ever reconciles it. It is **inert today**: the RPC
  server never populates `RpcHandshakeAck.ZoneToServerMapping` (`RpcServer.cs` sets only
  `response.ZoneId`; the property's sole initializer is `= new()` in `RpcMessage.cs:182`). Worth
  either deleting the parameter or fixing the semantics before anything starts filling it in.

> **Disposition: FIXED** (`bb9d5cf9c`), both items. `AddConnectionAsync` no longer takes a
> zone id — zone mappings are owned solely by `RefreshServerZoneMappings`, so the insert-only
> trap cannot be handed to a future caller. `RefreshServerZoneMappings` keeps its
> `zoneToServerMapping` parameter (a server may legitimately claim several zones for itself
> through it) but now honors its own stated principle: entries pointing at *other* servers
> are ignored instead of applied additively. Unit-tested, including a new case pinning that a
> cross-server re-point in an ack is not applied.

---

## New tests

Added to `test/Rpc/Orleans.Rpc.Tests/` (uncommitted, following validation-1's pattern of leaving its
adversarial tests for the fix session to land):

| File | Tests | Status |
|---|---|---|
| `ReconnectionLossDuringAttemptTests.cs` | 1 | **Passes** at HEAD, **fails** pre-fix (30.51 s vs 0.52 s). Covers the H1 spec sentence "a loss observed while an attempt is in flight SHALL fail that attempt", which had no test. |
| `ZoneRetentionTests.cs` | 3 | 2 pass (zone-targeted request during an outage; M4 end-to-end zone-change pruning), **1 fails → V2-1**. First multi-server zone coverage in `test/Rpc/`; closes the gap ROADMAP 1.3b tracks. |
| `FreshChaosProbes.cs` | 2 | 1 passes (H2's reconnection-disabled path), **1 fails → V2-2**. |
| `ShutdownLatencyProbes.cs` | 2 | Both pass. Regression guard for M2's new bounded wait (1 ms / 9 ms). |

Kept in the review scratchpad, not added to the repo:

- `ReconnectionAckRaceTests.cs` — the LiteNetLib man-in-the-middle proxy used to attack H1(b). Too
  timing-dependent to commit (the outcome regime is a coin flip on whether LiteNetLib flushes the
  fragmented ack before the shutdown packet), but it is the closest anyone has got to the wedge and is
  worth keeping for whenever 1.8 or a fault-injection seam makes it deterministic.
- `PreFixBehaviourProbes.cs` — five probes asserting the *pre-fix* behavior of M3, M4, L2 and L5, used
  to prove by inversion that the fixes changed exactly those behaviors (all pass on `5ccc9d475`; the
  M3-validator, L2 and L5 probes fail at HEAD, which is the point).

---

## Test-coverage status after this review

Closed by this review: multi-server zone retention during an outage; zone-change pruning end to end;
loss-during-attempt; H2's reconnection-disabled ordering; M2 shutdown latency.

Still open (all tracked in ROADMAP 1.3b, and I found no reason to disagree with deferring them):
initial `Connecting` lifecycle event; contract mismatch on reconnect; "reconnection SHALL NOT engage for
initial connection attempts"; jitter decorrelation under an N-client reconnect storm; M6's concurrent
re-registration scenario.

---

## Summary

The fix pass is honest and well-executed. Its dispositions verify one for one: every "fixed" item
reproduces on the pre-fix commit and is genuinely fixed at HEAD; the rejected item (L1 — the doc was the
bug, not the behavior) is correctly reasoned; the deferrals (H3, M5, M6, L4) are all really tracked, with
ROADMAP 1.8 and 1.3b naming the specific follow-up work rather than gesturing at it. Where the pass said
it could not write a test, I tried to write one anyway — and in one case (H1's loss-routing) succeeded,
which is a coverage win, while in the other (H1's wedge sub-case, and L3) I ended up agreeing with the
original judgment for reasons I can now state precisely rather than assume. No regressions.

The one thing that does not hold up is not in the fix pass at all — it is in the change's original
design, and the fix pass walked right past it while fixing its twin. **M4 fixed stale zone routing
during reconnection; nothing fixes it after `Failed`**, where the connection entry and its zone mapping
are deliberately deleted and the router quietly falls back to whatever server it can find. The
retention requirement's entire purpose is that a zone-targeted request must never land on a server that
does not serve that zone, and today it does exactly that as soon as a server gives up — silently, with a
successful-looking result. That is V2-1, and it deserves the same treatment M4 got.
