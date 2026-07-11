# Adversarial validation — `add-client-reconnection` (validation-1)

**Reviewer:** adversarial code review, 2026-07-09
**Change:** `openspec/changes/archive/2026-07-10-add-client-reconnection/` (archived on 88da2fb29;
published spec at `openspec/specs/rpc-client-resilience/spec.md`)
**Source item:** `granville/docs/CRITICAL-REVIEW-2026-07.md` § D4 ("No reconnection; connection loss is terminal")

**Commits reviewed** (identified via `git log --oneline` on `main`, most recent commits touching
`src/Rpc/**` and `test/Rpc/**` for this stage):

| Commit | Subject |
|---|---|
| `cf428ea38` | docs(openspec): propose add-client-reconnection (ROADMAP 1.3 / D4) |
| `3ca0084a2` | feat(rpc): automatic client reconnection with typed fail-fast semantics |
| `9ec50dee4` | feat(rpc): configurable LiteNetLib disconnect timeout |
| `0d0efc299` | test(rpc): reconnection coverage — server kill/restart, UDP blackhole, fail-fast |
| `2156db20f` | docs(rpc): connection-resilience guide, ROADMAP 1.3 done, close openspec tasks |
| `88da2fb29` | docs(openspec): archive add-client-reconnection, publish rpc-client-resilience spec |

> Note: the change was already archived when this review ran, so this file lives under
> `openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/` rather than the
> requested `openspec/changes/add-client-reconnection/reviews/`.

---

## Verification performed

- **Build:** `dotnet build test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj -c Release` — 0 errors
  (174 pre-existing nullable warnings, all in `Orleans.Rpc.Transport.Ruffles`).
- **Existing suite, `test/Rpc/`:**
  - `Orleans.Rpc.Tests` in isolation (`--filter ReconnectionTests|UdpDropReconnectionTests`): **7/7 pass**.
  - `Orleans.Rpc.Tests` full run, twice: **run 1 = 68 passed, 1 failed, 1 skipped; run 2 = 69 passed,
    0 failed, 1 skipped.** The run-1 failure is
    `ReconnectionTests.Exhausted_Attempts_Transition_To_Failed_And_Clean_Up` — it is **flaky, not
    deterministically broken**: it passed 3/3 times when run alone and 1/2 full-suite runs. The
    underlying race is real and is reproduced deterministically by a new test — see **H2**. The skip is
    the pre-existing `Ruffles_Many_Concurrent_Clients_...` (Ruffles is intentionally unsupported).
  - `Orleans.Rpc.Security.Tests`: **12/12 pass**.
- **New adversarial tests** (`test/Rpc/Orleans.Rpc.Tests/ReconnectionAdversarialTests.cs`,
  3 tests, all currently **FAIL** — that is their purpose):
  1. `Reconnect_Attempt_Against_Half_Open_Server_Is_Bounded_By_ConnectionTimeoutMs` → **H1(a)**
  2. `Stop_While_Reconnect_Attempt_In_Flight_Raises_No_State_Events_After_Closed` → **M1**
  3. `Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces` → **H2**

Chaos scenarios scripted beyond the shipped tests: **half-open peer** (accepts the UDP connection
and answers LiteNetLib keepalives, never acknowledges the RPC handshake — `HalfOpenLiteNetLibPeer`),
**silent blackhole socket** (bound UDP port that swallows datagrams with no ICMP, so a connect
attempt parks instead of failing fast), **stop racing an in-flight reconnect attempt**, and
**synchronous probing from inside the `Failed` event handler**. Scenarios examined by inspection but
not scripted: server port change (**M5** — unsupported, no API), reconnect storms (**M3** — jitter
exists, no validator, untested), reconnect racing an in-flight re-registration (**M6**).

Nothing was fixed. All findings below are reported only.

---

## Findings, ranked by severity

### H1 — `OnConnectionClosed` ignores every loss that is not in state `Connected`

`OutsideRpcClient.HandleConnectionLossAsync` returns immediately unless the entry's state is
`Connected` (`src/Rpc/Orleans.Rpc.Client/OutsideRpcClient.cs:846`). A reconnect attempt runs with
state `Reconnecting` for its whole duration, and an initial connect runs with state `Connecting`, so
a transport-level disconnect raised *during an attempt* is discarded entirely. Two distinct defects
fall out.

**(a) A half-open peer stalls every attempt for a hard-coded 30 seconds — CONFIRMED by test.**

The handshake wait at `OutsideRpcClient.cs:459-470` is `CancelAfter(TimeSpan.FromSeconds(30))`. No
`RpcClientOptions` value bounds it (`ConnectionTimeoutMs` bounds only `transport.ConnectAsync` at
`:437-449`), and the transport's `ConnectionClosed` cannot abort it because of the state guard above.
A peer that completes the LiteNetLib handshake and answers keepalive pings — a process restarted into
a wedged state, a stale peer, a middlebox that passes the small connect packet but drops the large
fragmented handshake ack — therefore consumes 30 s per attempt. With the default `MaxAttempts = 10`
the connection sits in `Reconnecting`, failing every request fast, for roughly five minutes before it
recovers or gives up. Recovery latency is not configurable.

```
Failed  ReconnectionAdversarialTests.Reconnect_Attempt_Against_Half_Open_Server_Is_Bounded_By_ConnectionTimeoutMs
  Reconnect attempt against a half-open server took 33.0s to fail.
  ConnectionTimeoutMs=2000 and InitialDelayMs=3000 budget 10.0s.
  [event] server-127.0.0.1:11721 Connected->Reconnecting        04:24:24.769
  [event] server-127.0.0.1:11721 Reconnecting->Reconnecting (attempt 1)  04:24:57.783   <-- +33.0s
```

**(b) A loss that lands between handshake-ack processing and the `Connected` transition wedges the
client permanently.**

`HandleHandshakeAck` completes `handshakeTcs` at `:722-725`, after `await
multiServerManifestProvider.UpdateFromServerAsync(...)` at `:706`. That `await` hops threads, freeing
LiteNetLib's receive thread. If the peer dies in that window, `OnPeerDisconnected` →
`RpcConnection.ConnectionClosed` → `HandleConnectionLossAsync` → **dropped** (state is
`Reconnecting`/`Connecting`). The connect path then proceeds to `connection.IsAvailable = true;
TransitionState(..., Connected, ...)` (`:480-481`).

The client is now `Connected` on a dead transport. LiteNetLib raises `OnPeerDisconnected` once per
peer, so no further loss event ever arrives, reconnection never re-engages, and every subsequent call
throws a raw `InvalidOperationException("Not connected to server.")` from
`LiteNetLibClientTransport.SendAsync:142` — *not* `RpcConnectionLostException`, because the
translation at `OutsideRpcClient.cs:1194-1199` only fires when the state is not `Connected`. The
connection is wedged for the life of the process.

Failure scenario: a server restarts, the client's reconnect attempt connects and receives the
handshake ack, and the server is killed again a few milliseconds later (a crash-loop, or a
zone-rebalance restart). The client reports `Connected`, routes zone-targeted traffic to it, and every
call fails with an untyped exception forever.

Both defects share one root cause and one fix direction: `OnConnectionClosed` must fault
`_handshakeCompletions[serverId]` and treat the loss as attempt failure when the state is `Connecting`
or `Reconnecting`; and the handshake wait should be bounded by a configurable budget.

---

### H2 — The `Failed` transition is announced before the cleanup it promises — CONFIRMED by test, and it makes a shipped test flaky

The spec states: *"When `MaxAttempts` is exhausted, the connection transitions to `Failed` and is
removed (connection entry, zone mappings, and server manifest)."*

`ReconnectLoopAsync` raises the event at `OutsideRpcClient.cs:992-993` and only *then* awaits
`CleanupAbandonedConnectionAsync` at `:995`. The disabled-reconnection path has the same inversion:
the `Failed` event is raised at `:871-874`, cleanup runs at `:907`. Because `RaiseConnectionStateChanged`
invokes handlers inline (`:344-354`), a handler observes a connection that is still registered in
`RpcConnectionManager`, still routable, and still present in the multi-server manifest.

The new test blocks inside the `Failed` handler — pinning the observation to the instant the event was
delivered — and issues a grain call:

```
Failed  ReconnectionAdversarialTests.Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces
  At the moment the Failed event was delivered the connection was still registered and routable
  (the call was rejected by the fail-fast path with RpcConnectionLostException)
```

`RpcConnectionLostException` means `ThrowIfConnectionNotUsable` rejected the call, i.e. the connection
entry was still in the manager. Had cleanup run first, `EnsureConnected()` would have thrown
`InvalidOperationException`.

This is not theoretical. The shipped test `ReconnectionTests.Exhausted_Attempts_Transition_To_Failed_And_Clean_Up:263`
asserts exactly `InvalidOperationException` after waiting for the `Failed` event, and it sometimes loses
the same race. It passed 3/3 times in isolation and 1 of 2 full-suite runs; the failing run:

```
Failed  ReconnectionTests.Exhausted_Attempts_Transition_To_Failed_And_Clean_Up [10 s]
  Assert.Throws() Failure: Exception type was not an exact match
  Expected: typeof(System.InvalidOperationException)
  Actual:   typeof(Granville.Rpc.RpcConnectionLostException)
  ---- Connection to RPC server server-127.0.0.1:11541 at 127.0.0.1:11541 is Failed; the request was not sent.
```

Its polling wait (`WaitForEventAsync` sleeps 25 ms between snapshots) usually hides the inversion by
giving `CleanupAbandonedConnectionAsync` time to finish; under load it does not. So `main` currently
carries a flaky test introduced by this change, and the API contract it guards is genuinely violated.
Fix: complete cleanup, then raise the event.

---

### H3 — The async-enumerable fault-on-loss requirement is implemented on unreachable code

Spec requirement *"Async-Enumerable Operations Fault on Connection Loss"*, task 2.7, and
`src/Rpc/docs/CONNECTION-RESILIENCE.md` ("Active `IAsyncEnumerable` streams carried by it fault with
`RpcConnectionLostException` instead of hanging") all describe behavior no consumer can reach.

`RpcGrainReference.InvokeAsyncEnumerableMethodAsync` (`src/Rpc/Orleans.Rpc.Client/RpcGrainReference.cs:52`)
is the only caller of `RpcAsyncEnumerableManager.CreateStream` and the only producer of
`RpcAsyncEnumerableRequest`. A repo-wide grep finds **zero callers** of it — the invokable-dispatch
migration (`replace-method-dispatch-with-invokables`, D1) removed the `int methodId` generated path it
depends on. Consequently `OutsideRpcClient.SendRequestAsync(RpcMessage)`'s `AssociateServer` call
(`:1258-1261`) never executes, `_activeOperations` is always empty, and
`RpcAsyncEnumerableManager.FailOperationsForServer` faults nothing. There is no test for the
requirement — `tasks.md` § 4 has no item for it.

Independently, the code is also wrong if it were ever revived: `InvokeAsyncEnumerableMethodAsync`
starts the send `Task.Run` (which reaches `AssociateServer`) at line 57, but registers the stream via
`CreateStream` at line 94 — *after*. `AssociateServer` silently no-ops when the stream is not yet in
`_activeOperations` (`RpcAsyncEnumerableManager.cs:119-125`), so losing that race permanently drops the
`streamId → serverId` association and the stream hangs forever on connection loss — precisely the
failure the requirement forbids. There is no synchronization between the two.

Either revive and test the path, or strike the requirement from the published spec and the doc.

---

### M1 — Deliberate shutdown raises state events after `Closed` — CONFIRMED by test

Spec scenario *"Deliberate shutdown is not a failure"*: *"WHEN the client is stopped via `StopAsync`
or disposed THEN each connection transitions to `Closed` and no `Reconnecting` or `Failed` transition
is raised for it."*

Stopping the client while a reconnect attempt is parked inside `transport.ConnectAsync` violates this.
`LiteNetLibClientTransport.ConnectAsync` rewrites caller cancellation into a `TimeoutException`
(`LiteNetLibClientTransport.cs:106-110`), and `DisconnectAllAsync` concurrently stops the attempt's
transport (`OutsideRpcClient.cs:552-556`). So the exception that reaches `ReconnectLoopAsync` is not an
`OperationCanceledException`, the cancellation filter at `:961` never matches, and the generic
`catch (Exception ex)` at `:965` raises a `Reconnecting → Reconnecting` progress event *after* the
client has been stopped.

```
Failed  ReconnectionAdversarialTests.Stop_While_Reconnect_Attempt_In_Flight_Raises_No_State_Events_After_Closed
  Deliberate shutdown raised non-Closed state events after StopAsync:
    server-127.0.0.1:11721 Reconnecting->Reconnecting (attempt 1)
```

Subscribers see the connection flip back to `Reconnecting` while `GetConnectionState` reports `Closed`
— the event stream and the state accessor disagree. The shipped
`Deliberate_Stop_Transitions_To_Closed_Not_Failed` misses this because it only stops a *Connected*
client.

Related, same file: `LiteNetLibClientTransport.StopAsync` sets `_netManager = null` (`:124`) while a
concurrent `ConnectAsync` may still execute `_netManager.Stop()` in its cancellation catch (`:108`) →
`NullReferenceException`.

---

### M2 — `StopAsync` never awaits the reconnect loop

`CancelReconnectLoops()` only signals the CTS; `OutsideRpcClient.StopAsync` (`:262-279`) returns while a
loop may still be unwinding — M1's post-`Closed` event proves it empirically. `HandleConnectionLossAsync`
is launched as an unobserved `_ = Task.Run(...)` (`:823`), so nothing observes its faults either.
Consequences:

- `Dispose()` (`:1389-1395`) can run `_connectionManager.Dispose()` under a loop that is inside
  `ConnectToServerCoreAsync`; `AddConnectionAsync` then throws `ObjectDisposedException`
  (`RpcConnectionManager.cs:48-49`), which is swallowed.
- An attempt that sets `_transports[serverId]` (`:422`) *after* `DisconnectAllAsync` has drained the
  dictionary (`:552`) leaks a bound UDP socket and LiteNetLib's threads past host shutdown, and if that
  attempt then succeeds the client emits `Closed → Connected` for a client that is already stopped.

Fix: retain the loop `Task` on `ConnectionStateEntry` and await it (with a bounded timeout) in
`StopAsync`.

---

### M3 — `RpcReconnectionOptions` documents constraints that nothing enforces

No `IConfigurationValidator` is registered for the reconnection options, even though
`RpcClusterClient.ValidateSystemConfiguration` (`:219-225`) already runs the validator pipeline at
construction. `RpcReconnectionOptions.JitterFactor`'s own XML doc says *"Must be in [0, 1)"*, and
nothing checks it.

- `JitterFactor >= 1.0` → the jitter multiplier goes negative → `Math.Max(0.0, capped * jitter)`
  (`OutsideRpcClient.cs:1003`) clamps to zero → attempts fire back-to-back with no backoff: a
  self-inflicted reconnect storm, precisely what the jitter exists to prevent.
- `MaxAttempts = 0` with `Enabled = true` → `Connected → Reconnecting → Failed` with `AttemptNumber = 0`
  and `_logger.LogError(lastError: null, ...)`. Neither the spec nor the options doc defines this.
- Negative `InitialDelayMs` or `BackoffMultiplier` degrade to a zero-delay hot loop.
- `InitialDelayMs = 0` with `MaxAttempts = -1`: around attempt 1024 `Math.Pow(BackoffMultiplier, n-1)`
  overflows to `+∞`, `0 * ∞ = NaN`, `Math.Min(NaN, MaxDelayMs) = NaN`, and
  `TimeSpan.FromMilliseconds(NaN)` throws inside the loop. That exception is unobserved (M2), so the
  entry is stranded in `Reconnecting` forever — no `Failed`, no cleanup, and no new loop can start
  because `HandleConnectionLossAsync` requires state `Connected`.

---

### M4 — Zone mappings are refreshed additively; stale zones are never pruned

Spec: *"On successful reconnection, zone mappings and the manifest SHALL be refreshed from the new
handshake acknowledgment."*

`RpcConnectionManager.UpdateZoneMappings` (`:91-101`) and `AddConnectionAsync`'s zone branch (`:73-77`)
only insert/overwrite `zoneId → serverId`. Nothing removes entries a server no longer claims; only
`RemoveConnectionAsync` (`:198-206`) prunes, and that runs on `Failed`/`Closed`, not on reconnect. A
server that restarts owning a different zone therefore leaves its previous zone still mapped to it:
`GetConnectionForZone(oldZone)` succeeds, the request is sent, and it lands on a server that no longer
serves that zone — silently, with no error. This is the exact misrouting the retention requirement was
written to prevent, moved from the outage window to the post-recovery window.

Untested: there is **no zone test anywhere in `test/Rpc/`** (`grep -rl Zone test/Rpc/Orleans.Rpc.Tests/` → no matches).

---

### M5 — `Failed` is terminal, with no public recovery path (and no way to follow a moved server)

`IRpcClient` exposes exactly `WaitForManifestAsync`, `ConnectionStateChanged`, `GetConnectionState`,
`GetConnectionStates`. `ConnectToServerAsync` lives on the `internal` `OutsideRpcClient` and is not
surfaced. Once `MaxAttempts` is exhausted the connection entry, its zone mappings, and its manifest are
removed and the application's only recourse is to tear down and rebuild the host — the very thing D4
set out to eliminate ("Every consumer would have to build their own reconnect layer").

The same gap covers the **server port change** scenario: `ReconnectLoopAsync` always retargets the
original `IPEndPoint` captured at loss time (`:929`, `:958`), and no public API lets the application
supply a new endpoint. A server that comes back on a different port is unreachable without recreating
the client. Neither the spec nor the design acknowledges this; `MaxAttempts = -1` (retry forever) is the
only way to avoid the dead end, and it trades it for an unbounded retry loop.

---

### M6 — The re-registration hook carries no connection generation, so a reconnect races an in-flight re-registration

The spec's *"Application Re-Registration Hook After Reconnect"* requirement makes
`Connected(IsReconnection = true)` the contract for re-establishing server-side per-connection state.
`CONNECTION-RESILIENCE.md` documents the pattern as:

```csharp
if (e.NewState == RpcConnectionState.Connected && e.IsReconnection)
    _ = Task.Run(() => grain.Subscribe(myObserverRef));  // don't block the handler
```

Because the handler must not block, the re-registration is necessarily concurrent with the framework's
connection state machine. If a second loss + reconnect occurs while that `Subscribe` is in flight, the
application has no way to detect that its call belongs to a superseded connection.
`RpcConnectionStateChangedEventArgs` carries `AttemptNumber` — which resets per outage — but no
monotonic connection generation, and `IRpcClient` exposes no equivalent. Two `Connected(IsReconnection)`
events can drive two overlapping re-registrations whose completion order is unspecified, or a subscribe
issued for generation *N* can land on generation *N+1* (double-subscribe) or on a connection that has
already been replaced (silently dropped, leaving the app believing it is subscribed).

Adding a monotonically increasing `ConnectionGeneration` to the event args and to `IRpcClient` would let
applications discard stale work. Untested; no scenario in the spec covers concurrent reconnects during
re-registration.

---

### L1 — "Handlers run on background threads" is false for the initial connect

`RaiseConnectionStateChanged` invokes handlers inline. For the initial connection that inline call runs
on the `IHost.StartAsync` thread (`StartAsync` → `ConnectToInitialServersAsync` → `ConnectToServerCoreAsync`
→ `TransitionState`). Both the spec ("Event handlers run on background threads") and the XML doc on
`RpcConnectionStateChangedEventArgs` assert otherwise. A blocking handler stalls host startup rather than
a background thread.

### L2 — Null connection can be stored in `RpcConnectionManager`

`HandleHandshakeAck:689-691` passes `_connectionManager.GetConnection(serverId)` straight into
`AddConnectionAsync` with no null check; `AddConnectionAsync` stores whatever it is
(`RpcConnectionManager.cs:52`). A subsequent `GetConnectionForRequest`'s
`_connections.Values.FirstOrDefault(c => c.IsAvailable)` (`:173`) would `NullReferenceException`.
Currently unreachable only because a removed connection is also disposed and unsubscribed.

### L3 — Unobserved faulted task in the loss/send race

`FailPendingRequestsForServer` (`:1029-1044`) can `TrySetException` on a `TaskCompletionSource` that
`SendRequestAttemptAsync`'s post-registration re-check (`:1135-1140`) then abandons by throwing its own
exception. The faulted `Task` is never awaited → `TaskScheduler.UnobservedTaskException`.

### L4 — `SendRequestAsync(RpcMessage)` lacks the hardening of `SendRequestAttemptAsync`

The stream/cancel overload (`:1212-1295`) has neither the post-registration state re-check nor the
transport-error → `RpcConnectionLostException` translation, so a send racing loss detection surfaces the
untyped `InvalidOperationException("Not connected to server.")`. Its `RpcAsyncEnumerableCancel` branch
also selects `connections.Values.First()` (`:1242`) — an arbitrary connection, possibly a *different*
server's `Reconnecting` placeholder, which then fails the cancel with a connection-lost error for a
server the stream never used. Both paths are currently unreachable (H3).

### L5 — A disposed `RpcConnection` stays registered between reconnect attempts

`ConnectToServerCoreAsync`'s reconnect-failure path disposes the connection (`:493`) but deliberately
leaves it registered in `RpcConnectionManager` as the routing placeholder until the next attempt's
`AddConnectionAsync` replaces it. Safe today only because `ThrowIfConnectionNotUsable` rejects requests
first; any future caller that reaches `RpcConnection.SendAsync` gets `ObjectDisposedException` instead of
`RpcConnectionLostException`.

### L6 — Documentation drift

`src/Rpc/docs/CONNECTION-RESILIENCE.md` links `openspec/changes/add-client-reconnection/proposal.md`,
which moved to `openspec/changes/archive/2026-07-10-add-client-reconnection/` in `88da2fb29`. Its
"Test coverage" section also overstates what the suite verifies (see below).

---

## Test-coverage gaps

Every published requirement mapped against `test/Rpc/`:

| Spec requirement / scenario | Covered? |
|---|---|
| Connection State Model — "Initial connection lifecycle" (`Connecting → Connected`, `IsReconnection = false`) | **No.** No test anywhere asserts `RpcConnectionState.Connecting`. |
| Connection State Model — transport-level loss | Yes (`ReconnectionTests`, `UdpDropReconnectionTests`) |
| Connection State Model — deliberate shutdown | Partial. Only from `Connected`; stopping while `Reconnecting` is untested and broken (**M1**) |
| Automatic Reconnection — server restart mid-traffic | Yes |
| Automatic Reconnection — attempts exhausted | Yes, but the test is order-dependent (**H2**) |
| Automatic Reconnection — reconnection disabled | Yes |
| Automatic Reconnection — contract mismatch on reconnect fails loudly | **No test.** Implemented, never exercised. |
| Automatic Reconnection — "SHALL NOT engage for initial connection attempts" | **No test.** |
| Fail-Fast In-Flight Request Semantics (all 3 scenarios) | Yes |
| Async-Enumerable Operations Fault on Connection Loss | **No test, and unreachable code** (**H3**) |
| Application Re-Registration Hook | Partial. Happy path only; concurrent reconnect during re-registration untested (**M6**) |
| Zone Mapping and Manifest Retention During Reconnection (both scenarios) | **No test.** Every reconnection test uses exactly one server; the requirement is specifically about *not* falling back to a different server. Stale-zone pruning is also broken (**M4**). |
| Configurable Transport Disconnect Detection (LiteNetLib) | Yes (`UdpDropReconnectionTests`) |

Also untested: reconnect storms (N clients reconnecting at once — jitter exists but its decorrelation is
unverified), half-open peers (**H1**, now covered by the new failing test), and option validation (**M3**).

---

## New tests added

`test/Rpc/Orleans.Rpc.Tests/ReconnectionAdversarialTests.cs` — three tests, all currently failing.

1. **`Reconnect_Attempt_Against_Half_Open_Server_Is_Bounded_By_ConnectionTimeoutMs`** (→ H1a)
   Stands up a `HalfOpenLiteNetLibPeer`: a bare `NetManager` that accepts the client's connection and
   answers keepalives but silently swallows the RPC handshake. Asserts the attempt fails within
   `InitialDelayMs + ConnectionTimeoutMs + 5 s`. Observed: **33.0 s** against a 10 s budget.

2. **`Stop_While_Reconnect_Attempt_In_Flight_Raises_No_State_Events_After_Closed`** (→ M1)
   Binds a silent `UdpClient` to the server port so the reconnect attempt parks inside
   `transport.ConnectAsync` (no ICMP port-unreachable), then stops the client mid-attempt. Snapshots the
   event count immediately before `StopAsync` and asserts every subsequent event is `Closed`. Observed:
   a `Reconnecting → Reconnecting (attempt 1)` event after the stop.

3. **`Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces`** (→ H2)
   Blocks inside the `Failed` handler — which `RaiseConnectionStateChanged` invokes inline on the
   reconnect-loop thread, strictly before `CleanupAbandonedConnectionAsync` — and probes with a grain
   call. Asserts the call is *not* rejected by the fail-fast path (which would prove the connection is
   still registered). Observed: `RpcConnectionLostException`, i.e. cleanup had not run.

---

## Summary

The change delivers its headline promise: a real per-server state machine, typed fail-fast semantics, a
correct backoff formula with jitter, and the server-restart round trip works end to end. The defects
cluster in the *edges of the state machine* rather than its centre:

- the loss handler only listens in one state (**H1**), so half-open peers stall recovery and a
  narrowly-timed loss wedges the client `Connected` on a dead transport;
- transitions are announced before the work they announce is done (**H2**), which already flakes a
  shipped test;
- shutdown is not synchronised with the loop it cancels (**M1**, **M2**);
- one published requirement is implemented on code no consumer can reach (**H3**);
- the two requirements with the most surface area — zone-mapping refresh (**M4**) and the
  re-registration hook under concurrent reconnects (**M6**) — have no tests at all, and the multi-server
  case that motivates zone retention is never exercised.
