Fix commits: c29b8550e..c29b8550e

# Validation-1 — adversarial review of `rework-async-enumerable-streaming` (ROADMAP 1.8)

**Reviewer:** WP1.8 Stage 2 (adversarial validation), 2026-07-12
**Scope:** commits `f6fdc09e5..1c8dbbb65` (proposal, `feat(rpc)!` impl `c8a0555ee`, test suite
`1456dbfb0`, docs `1c8dbbb65`) against `openspec/changes/rework-async-enumerable-streaming/`
(proposal, design D-1..D-10, tasks, and the two spec deltas `rpc-async-enumerable`,
`rpc-client-resilience`).
**Method:** read the full change + implementation
(`RpcAsyncEnumerableGrainExtension`, `SimpleRpcGrainContext` wiring,
`RpcConnection.AuthorizeRequestAsync`, `RpcServerOptions`, the stock Orleans client machinery
in `AsyncEnumerableRequest.cs`), built `test/Rpc`, ran the streaming + security suites,
empirically confirmed the two highest findings with throwaway scratch tests (since removed),
and added two permanent adversarial tests.

## Stage 3 fix-pass dispositions (2026-07-12)

- **F1 — fixed.** Independently reproduced with the permanent
  `Authorized_Stream_Polls_And_Teardown_Bypass_Default_Deny_Filter` regression: before the
  fix, an allowed stream faulted when `MoveNext` reached the default-deny filter as
  `IAsyncEnumerableGrainExtension`, then its `DisposeAsync` was denied too. Continuation and
  teardown calls now inherit the authorized start decision as D-8 specifies; malformed/other
  extension calls remain filtered, and unknown stream ids still return the extension's
  missing-enumerator result. The regression consumes three items and verifies server-side
  `finally` execution after early disposal.
- **F2 — fixed.** Independently reproduced with
  `Deactivation_Wakes_A_Parked_Stream_Poll_Within_The_Deactivation_Budget`: before the fix, a
  four-second parked poll outlived the 500 ms deactivation budget, emitted the reported
  in-flight-turn warning, and had not torn down after two seconds. Activation-level
  deactivation now signals parked polls before waiting for the turn drain; cancellation and
  enumerator disposal still occur after the drain, preserving legal iterator teardown and
  the one-live-activation guarantee. Server shutdown deliberately keeps transport-loss
  precedence so the existing resilience contract still yields `RpcConnectionLostException`
  rather than `EnumerationAbortedException`; its bounded-shutdown warning is not the spurious
  activation-deactivation warning at issue.
- **F3 — fixed.** Independently reproduced with
  `Orphan_Sweep_Does_Not_Expire_An_Active_Long_Poll`: with a 3 s poll and 250 ms expiration,
  the pre-fix sweep expired the enumeration while that exact request was still awaited.
  Entries now track active polls under the enumerator-table lock; the sweep only expires idle
  entries, and the last-seen timestamp is refreshed when a poll finishes. The deliberately
  inverted-options regression now survives the sweep and later tears down normally.
- **F4 — fixed.** Independently reproduced over the public extension protocol with
  `Type_Mismatched_Poll_Disposes_The_Server_Enumerator`: before the fix, polling an `int`
  enumeration id as `string` threw but left the producer alive. A type mismatch now removes
  the entry and awaits safe cancellation/disposal before returning `InvalidCastException`;
  the regression verifies the producer's `finally` runs.
- **F5 — fixed (validation coverage).** The validator's
  `Overloaded_Streaming_Methods_Resolve_By_Invokable_Identity` test was independently rerun
  and passes. This was a coverage gap, not a behavioral defect; commit `9cf075380` had already
  added the permanent overload regression before this fix pass.
- **F6 — fixed (validation coverage).** The validator's
  `Slow_Consumer_Does_Not_Let_A_Fast_Producer_Buffer_Ahead` test was independently rerun and
  passes. This was a coverage gap, not a behavioral defect; commit `9cf075380` had already
  added the permanent slow-consumer regression before this fix pass.

Post-fix verification: `StreamingTests` **17/17**; `Orleans.Rpc.Security.Tests` **12/12**;
the RPC gate excluding only the two named pre-existing reconnection timing flakes below
**149 passed / 1 skipped / 0 failed**. The unfiltered gate reproduced the report's unchanged
baseline exactly (**149 passed / 2 failed / 1 skipped**); those out-of-scope failures remain
tracked in the archived `add-client-reconnection` validation reviews and were not changed.
`openspec validate rework-async-enumerable-streaming --strict` passes.

## Verdict

The core design is sound and the happy paths hold up: overload resolution, ordering, empty
streams, typed faults, concurrency, batching, heartbeats, consumer cancel/`break` teardown,
deactivation abort, server-kill fault, and orphan expiry all behave as specified, and the
"no unbounded buffering" guarantee is real. **However, one Medium/High correctness+security
defect is confirmed** (F1: authorization of poll/teardown calls breaks streaming and leaks
enumerators under any authorization filter that is not allow-by-default), plus one confirmed
Medium latency/observability wart (F2) and two lower-severity issues. The lone authorization
test in the suite masks F1 because its filter is allow-by-default.

Test baseline after this review: `Orleans.Rpc.Tests` = **145 passed / 2 failed / 1 skipped**
(148 total = 146 prior + 2 new). The 2 failures are the pre-existing, documented environmental
reconnection flakes (`ReconnectionTests.Exhausted_Attempts_Transition_To_Failed_And_Clean_Up`,
`ReconnectionAdversarialTests.Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces`) —
symptom "Expected connection state event not observed within 60s; seen Connected->Reconnecting,
Reconnecting->Closed", entirely in the reconnection state machine, untouched by this change.
`Orleans.Rpc.Security.Tests` = 12/12. `StreamingTests` = 13/13.

---

## Findings (ranked by severity)

### F1 — [Medium/High, CONFIRMED] Poll & teardown authorization breaks streaming and leaks server-side enumerators under a default-deny / whitelist filter

**Where:** `src/Rpc/Orleans.Rpc.Server/RpcConnection.cs` `AuthorizeRequestAsync`
(lines ~243–283) + `TryGetInnerStreamRequest` (~285–298); design D-8 / spec
`rpc-async-enumerable` "Stream Start Is Authorized Against the Streamed Method".

**What the spec/design promises:** D-8 and the code comment state that `MoveNext`/`DisposeAsync`
polls "carry only the caller-minted 128-bit request id and are **authorized implicitly by the
start**." The spec says "Subsequent polls and teardown for an established enumeration are
correlated by the caller-supplied 128-bit request id and **require no separate
authorization**."

**What the code actually does:** `AuthorizeRequestAsync` runs the configured
`_authorizationFilter` on **every** request. It only unwraps the inner streamed-method request
for `StartEnumeration` (via `TryGetInnerStreamRequest`, which finds the `IInvokable` argument).
For `MoveNext<T>(Guid)` and `DisposeAsync(Guid)` there is no `IInvokable` argument, so the unwrap
returns false and the filter is invoked with `method = IAsyncEnumerableGrainExtension.MoveNext /
DisposeAsync` and `interfaceType = IAsyncEnumerableGrainExtension`. Polls/teardown are **not**
skipped or implicitly authorized — they are actively re-evaluated against the extension's own
method metadata, which carries no app attributes and is not an app interface.

**Failure scenario (confirmed empirically):** With authorization enabled and a *default-deny /
whitelist* filter (a standard, recommended RBAC posture — "permit only these app grain
interfaces/methods, deny everything else"):
- `StartEnumeration` unwraps to the streamed app method → **allowed**; the server creates the
  enumerator and returns the first result.
- The next `MoveNext` poll is authorized against `IAsyncEnumerableGrainExtension` → **denied**.
  The consumer's `await foreach` faults mid-stream with an `InvalidOperationException`
  ("Authorization denied: Interface IAsyncEnumerableGrainExtension not whitelisted"), even
  though the user is fully authorized for the streamed method.
- The client proxy's `DisposeAsync(requestId)` teardown is **also denied**, so the teardown
  call never reaches `RpcAsyncEnumerableGrainExtension.DisposeAsync`. The server-side
  enumerator is **leaked** until the orphan-expiry sweep disposes it (default 2 minutes), and
  the producer's `finally` block does not run until then. Observed client log:
  "Failed to dispose async enumerator. … RPC call to IAsyncEnumerableGrainExtension.DisposeAsync
  … failed: Authorization denied."

Fully-synchronous streams that complete inside the single `StartEnumeration` call (e.g.
`Counted(n)`) mostly dodge the mid-stream fault (no `MoveNext` needed), but their
`DisposeAsync` teardown is still denied — harmless there only because the server already
removed the enumerator on completion.

**Why the suite misses it:** the sole authz test (`Stream_Start_Is_Authorized_Against_The_
Streamed_Method`) uses `DenySecuredNumbersFilter`, which returns `Success()` for everything
except one method *name* — allow-by-default. So `MoveNext`/`DisposeAsync` are permitted and the
gap is invisible. There is no test with a role-required or whitelist (default-deny) filter.

**Confirmation:** a scratch test with a whitelist filter (`GrainInterface == typeof(
IStreamingTestGrain)` allow, else deny) enumerating `Endless(...)` reproduced both the mid-stream
"Authorization denied" fault on `MoveNext` and the denied-`DisposeAsync` enumerator leak. Scratch
test removed after confirmation.

**Suggested direction (not applied — reporting only):** honor D-8 literally — for an established
enumeration, `MoveNext`/`DisposeAsync` should carry the start-time authorization decision rather
than be re-filtered against the extension interface. Options: skip the filter for
`IAsyncEnumerableGrainExtension.MoveNext`/`DisposeAsync` (rely on the unguessable 128-bit id +
connection/grain scoping, as the spec already argues), or record the authorized request-ids per
connection at start and admit polls whose id is known. Teardown especially must never be
denied, or every default-deny deployment leaks enumerators.

---

### F2 — [Medium, CONFIRMED] Deactivating a grain with a parked long-poll blocks the drain up to `AsyncEnumerableMoveNextTime` and logs a spurious deactivation-timeout warning

**Where:** `SimpleRpcGrainContext.DeactivateCoreAsync` (drain at ~399–410, extension teardown at
~412–441) interacting with `RpcAsyncEnumerableGrainExtension.MoveNextCoreAsync` slow path
(~234–245); design D-6.

**Mechanism:** a parked `MoveNext` long-poll is an in-flight `[AlwaysInterleave]` turn
(`_inFlightTurns >= 1`). Deactivation drains `WhenAll(drainTail, drained)` and `drained`
completes only when `_inFlightTurns` reaches 0 — i.e. when the parked poll returns. The parked
poll returns either when the producer yields or after `AsyncEnumerableMoveNextTime` (heartbeat).
The CTS that would end the poll promptly is only cancelled by the extension's `DisposeAsync`,
which runs **after** the drain. So deactivating a grain whose producer is slower than
`AsyncEnumerableMoveNextTime` is delayed by up to a full `moveNextTime` (10 s default). Because
`DeactivationTimeout` default (2 s) < `moveNextTime` default (10 s), the drain's
`WaitAsync(DeactivationTimeout)` trips its `TimeoutException` and logs
"Deactivation of grain … still has in-flight turns after 00:00:0X; waiting for them to complete"
on **every** such deactivation.

**Confirmation:** scratch test (moveNextTime 3 s, DeactivationTimeout 1 s, producer parks 30 s):
observed the warning firing and `DeactivateSelf → producer finally` taking ~1.5 s (the remaining
parked-poll time), with the consumer correctly ending in `EnumerationAbortedException`. Scratch
test removed.

**Severity:** not a correctness bug — the abort surfaces correctly — but it is a real latency
and log-noise wart, and an ordering smell: cancelling the extension's per-enumeration CTSes as
part of (or immediately before) the drain would let parked polls return promptly and avoid the
spurious warning. The existing `Deactivation_Mid_Stream_...` test does not exercise this because
its producer (`Endless(50ms)`) yields far faster than the 10 s default poll bound, so its polls
never park near the bound.

---

### F3 — [Low–Medium, PLAUSIBLE] Orphan sweep ignores the design's "no productive pending MoveNextAsync" guard; a misconfiguration cancels active polls with the wrong exception

**Where:** `RpcAsyncEnumerableGrainExtension.SweepExpired` (~371–404) vs design D-5
("Enumerators whose last poll is older than … **and that have no productive pending
MoveNextAsync** are cancelled"); `MoveNextCoreAsync` does not refresh `LastSeenTimestamp` during
the parked `Task.WhenAny` wait (~234–262 — it is set at entry, then again only after the wait).

**Mechanism:** the sweep expires purely on `now - LastSeenTimestamp > expiration`, with no check
for a parked productive `MoveNextTask` (unlike the design's stated guard). `LastSeenTimestamp`
is stamped at `MoveNext` entry and not refreshed for the duration of the long-poll wait. With
default options (moveNextTime 10 s ≪ expiration 120 s) this is harmless because the client
re-polls on each heartbeat, refreshing the stamp every ~10 s. But if `AsyncEnumerableMoveNextTime`
is configured `>=` `AsyncEnumerableExpirationTime`, a single in-flight long-poll can outlive the
expiration window; the sweep then cancels+disposes an enumerator that a poll is actively awaiting.
The consumer receives `OperationCanceledException` (the producer observing its cancelled token)
rather than the spec-mandated `EnumerationAbortedException`, and there is a mid-poll
`enumerator.Current` / `DisposeAsync` race on the just-swept entry. No validation prevents the
misconfiguration.

**Severity:** misconfiguration-gated; defaults are safe. Worth either implementing the D-5
"productive pending" carve-out, refreshing `LastSeenTimestamp` across the parked wait, or
validating `moveNextTime < expiration` at startup.

---

### F4 — [Low, PLAUSIBLE] `MoveNext<T>` type-mismatch throws without disposing, leaking the enumerator

**Where:** `RpcAsyncEnumerableGrainExtension.MoveNext<T>` (~142–146). If the stored enumerator
is not `IAsyncEnumerator<T>`, it throws `InvalidCastException` **without** removing the entry or
disposing the enumerator — the enumerator lingers until orphan expiry, unlike every other error
path in the class (which does `RemoveAndDisposeAsync`). Only reachable from a malformed/hostile
client (a well-behaved generated proxy always polls with the matching `T`), so low severity, but
it is an inconsistent leak path. Same nit applies to the fresh `InvalidOperationException`
duplicate-id path in `StartEnumeration` — there it *does* dispose the fresh entry, which is the
correct pattern `MoveNext` should follow.

---

### F5 — [Test gap, now closed] Overloaded streaming methods were untested

The `rpc-async-enumerable` spec explicitly requires method identity "including overload
resolution," and the review prompt called out "overloaded streaming methods," but no test
covered two `IAsyncEnumerable<T>` overloads. **Added** `Overloaded_Streaming_Methods_Resolve_By_
Invokable_Identity` (two `Overloaded` overloads differing in arity, asserting each reaches its
own implementation). **Passes** — the invokable-carried identity does resolve overloads
correctly; the claim held but was previously unverified.

---

### F6 — [Test gap, now closed] No slow-consumer-vs-fast-producer buffering test

The existing backpressure test checks producer advancement after a *single* `MoveNext`; nothing
exercised a genuinely slow consumer (pauses between pulls) against a fast synchronous producer to
confirm the "no unbounded buffering" guarantee under real consumer-side latency. **Added**
`Slow_Consumer_Does_Not_Let_A_Fast_Producer_Buffer_Ahead` (batch size 1, 300 ms pauses,
asserting the producer never yields more than `pulled+1` and stops well short of the full stream
on early dispose). **Passes** — buffering is genuinely bounded; the client proxy holds at most
one batch and the server advances only on poll.

---

## Tests added (permanent, both passing)

- `test/Rpc/Orleans.Rpc.Tests/StreamingTests.cs`:
  `Overloaded_Streaming_Methods_Resolve_By_Invokable_Identity`,
  `Slow_Consumer_Does_Not_Let_A_Fast_Producer_Buffer_Ahead`.
- Probe surface: `IStreamingTestGrain.Overloaded(int)` / `Overloaded(int,int)` +
  `StreamingTestGrain` implementations (yield `1000+count` / `2000+a+b` for identity assertions).

## Things verified as correct (no defect)

- Enumerator not leaked when the producer throws in `GetAsyncEnumerator` or the first `MoveNext`
  (both dispose + rethrow the original type).
- The turn-accounting protects `StartEnumeration`'s first-batch iteration from concurrent
  extension teardown (teardown waits for `_inFlightTurns == 0`).
- Consumer `break` / `WithCancellation` → `DisposeAsync` → CTS cancel → producer `finally`,
  with the pending advance awaited before `enumerator.DisposeAsync()` (legal-dispose discipline).
- Batch shape (`Element` / `Batch` / `CompletedWithElement` / `CompletedWithBatch`) matches the
  stock `AsyncEnumeratorProxy` client contract.
- Infinite synchronous producers are bounded by `MaxBatchSize` per poll (no server-side spin).
- `VoidTaskResultCodec` deletion is correct; no remaining `object`-typed payload relied on it.
