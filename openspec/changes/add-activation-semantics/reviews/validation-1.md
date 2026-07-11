Fix commits: 4eea4bdd7..ca80c5d6d

# Adversarial validation — add-activation-semantics (validation-1)

**Date:** 2026-07-10
**Reviewer:** Claude (Opus 4.8, xhigh) — adversarial concurrency review
**Scope:** CRITICAL-REVIEW-2026-07 item **D5** ("Single-threaded turn-based execution" + "Lifecycle
+ eviction"), OpenSpec change `openspec/changes/add-activation-semantics/`.

## Dispositions (fix pass, 2026-07-10, Fable 5)

Every finding was independently re-verified before any change was made; F1 reproduced exactly as
reported (the validator's test failed on pre-fix HEAD with the described event ordering).

| Finding | Disposition |
|---|---|
| **F1** (Medium — `DeactivationTimeout` abandons a live turn; successor overlap; `OnDeactivateAsync` over an in-flight turn) | **Fixed** (`4eea4bdd7`). The deactivation drain is now unbounded — in-flight turns are never abandoned, so `Deactivated` completes (and a successor can be created) only after turns actually finish; both spec invariants hold unconditionally. `DeactivationTimeout` now bounds only the `OnDeactivateAsync` hook (fresh budget — also fixes the folded-in already-cancelled-token defect) and `RpcCatalog.OnStop`'s shutdown *wait* (an activation abandoned by that wait stays `Deactivating`, so no successor is possible; shutdown proves bounded by the new `Shutdown_With_Stuck_Turn_Completes_Within_Bound` test). The validator's `Turn_Outliving_DeactivationTimeout_Does_Not_Overlap_Its_Successor` is now a green regression test (red on pre-fix HEAD), extended to assert the hook's fresh token. Spec gained a scenario for this case; docs/design/ROADMAP updated (`ca80c5d6d`). |
| **F2** (Low/informational — no server-side turn timeout; abandoned turns keep running) | **Accepted + documented** (`ca80c5d6d`): recorded in `design.md` risks — a stuck turn now also delays its successor indefinitely (consequence of the F1 fix), nothing stops stuck work, shutdown only stops *waiting* for it. Implementing a real turn timeout stays out of scope for the minimal implementation (same stance as the original design; client-side timeouts bound callers). |
| **F3** (Low — single-flight activation captures the first caller's `CancellationToken`) | **Fixed** (`4eea4bdd7`). `EnsureActivatedAsync` no longer links any caller's token into the shared activation task (`OnActivateAsync` receives `CancellationToken.None`); a caller's token now bounds only that caller's wait via `WaitAsync`. The latent hazard the validator flagged is structurally unreachable. |
| **F4** (Informational — "enqueue order" is server-arrival order, not client-send order) | **Fixed by documentation** (`ca80c5d6d`): clarifying sentence added to the spec requirement and to `ACTIVATION-SEMANTICS.md`. |

Re-verification after the fix: full `test/Rpc` suite = 87 tests, 83 passed, 1 skipped (Ruffles,
by design), 3 failed — all three the known pre-existing `ReconnectionAdversarialTests` failures
(untracked file, fail identically on clean HEAD, ROADMAP 1.3 territory, unrelated to this change).
All 11 `ActivationSemanticsTests`, `RetryCorrelationTests`, and the 3 review tests pass.

## Commits reviewed

The three most recent commits on `main` implementing this change:

- `3ed128559` feat(rpc): activation semantics - serial turns, lifecycle hooks, idle eviction
- `bcff1be79` test(rpc): activation semantics coverage; RetryProbeGrain opts into reentrancy
- `593f4d1ef` docs(rpc): activation-semantics guide; ROADMAP 1.5 done

Primary files: `SimpleRpcGrainContext.cs` (turn queue + state machine + lifecycle),
`RpcCatalog.cs` (single-flight activation, eviction timer, shutdown drain, invoke retry loop),
`RpcConnection.cs` (dispatch through `RpcCatalog.InvokeAsync`),
`RpcGrainRuntime.cs` (RPC `IGrainRuntime`, `DeactivateOnIdle`),
`RpcServerOptions.cs` (`ActivationCollectionAge`/`Quantum`/`DeactivationTimeout`).

## Method

Static race-hunt of the queue/state-machine/eviction code, focused on the three attack surfaces
called out for this review: (1) an awaited `Task.Delay`/async continuation deadlocking the queue or
blocking other activations; (2) eviction races against in-flight/queued requests; (3) `[Reentrant]`
opt-out correctness and non-opted-in grains never running concurrently. Then: build
`test/Rpc/Orleans.Rpc.Tests`, run the suite, and add two adversarial tests that try to break the
change.

## Build & test results

- **Build:** `dotnet build test/Rpc/Orleans.Rpc.Tests -c Release` → **succeeds** (0 errors; the RPC
  source is consumed by the test project via ProjectReference, so the suite exercises the newly
  committed code, not a stale package).
- **Suite:** `Orleans.Rpc.Tests` = **86 tests: 81 passed, 4 failed, 1 skipped.**
  - The 11 `ActivationSemanticsTests` (the change's own tests): **all pass.**
  - `RetryCorrelationTests` (directly affected — `RetryProbeGrain` is now `[Reentrant]`): **passes.**
  - Of the 4 failures: **1 is my intentional bug-demonstrating test** (F1, below); **3 are
    pre-existing `ReconnectionAdversarialTests` failures** in an *untracked* file
    (`ReconnectionAdversarialTests.cs`) that fail identically on clean HEAD and are unrelated to
    this change (client-side reconnection state-machine gaps from ROADMAP 1.3).
  - The 1 skipped test is the Ruffles stress test (Ruffles fails fast by design).
- **No regressions** are attributable to the activation-semantics change.

Environment note: `Host.CreateDefaultBuilder()` installs a config file-watcher per host; on this
machine the inotify instance limit (1024) is nearly exhausted by unrelated long-running services,
so the suite must be run with `DOTNET_hostBuilder__reloadConfigOnChange=false` (and
`DOTNET_ROLL_FORWARD=Major` for the net8.0 test host on a .NET 10 SDK) or hosts fail to start with
`IOException: inotify instances ... limit reached`. This is a *test-harness* constraint, not a
product defect.

---

## Findings (ranked by severity)

### F1 — MEDIUM — `DeactivationTimeout` abandons a live turn, letting a successor activation overlap the still-running predecessor and running `OnDeactivateAsync` over an in-flight turn

**Two explicit spec requirements are violated on the deactivation-timeout path:**

> "The server SHALL invoke `OnDeactivateAsync` … **after all in-flight turns for that activation
> have completed.**"

> "The server SHALL maintain **at most one live activation per grain id.** … the successor's
> `OnActivateAsync` starts only after the predecessor's `OnDeactivateAsync` completed."

**Root cause.** `SimpleRpcGrainContext.DeactivateCoreAsync` (`SimpleRpcGrainContext.cs:356-420`)
bounds the whole deactivation by `DeactivationTimeout` (default **2 s**,
`RpcServerOptions.cs:70-75`). When a turn runs longer than that budget, the drain
`await drainTail.WaitAsync(timeoutCts.Token)` throws `OperationCanceledException` (caught at
`:389-394`, logged as "abandoned in-flight turns"), and execution **falls through** to:

1. run `OnDeactivateAsync` (`:396-408`) — *while the turn body is still executing*, and
2. the `finally` (`:410-419`) sets state `Deactivated`, completes `_deactivatedTcs`, and calls
   `_onDeactivated` → `RpcCatalog.TryRemoveActivation` (`RpcCatalog.cs:191, 204-212`) which
   **removes the activation from `_activations` while its turn is still running.**

Once removed, the next request for that grain id takes the `GetOrAdd` fresh-`Lazy` path
(`RpcCatalog.cs:145-148`) and **creates + activates a successor** that runs concurrently with the
abandoned predecessor turn. The predecessor's grain instance is still live and may still be mutating
state / performing side effects.

Reachability (idle collection is **not** a trigger — `TryDeactivateIfIdle` requires
`_inFlightTurns == 0`, `SimpleRpcGrainContext.cs:308`). The reachable triggers are:
- **`DeactivateOnIdle()` called from a grain whose turn keeps running** past the budget (e.g. a
  self-deactivating turn that then awaits a slow downstream call; or, on a `[Reentrant]` grain, one
  turn calls `DeactivateOnIdle()` while a long interleaved turn is still in flight).
- **Server shutdown** (`RpcCatalog.OnStop`, `RpcCatalog.cs:70-109`) with a long in-flight turn.

**Failure scenario (reproduced).** New test
`ActivationSemanticsReviewTests.Turn_Outliving_DeactivationTimeout_Does_Not_Overlap_Its_Successor`
sets `DeactivationTimeout=500ms`, `ActivationCollectionAge=Zero`, then calls a grain method that
records `turn-start`, calls `DeactivateOnIdle()`, awaits `Task.Delay(3000)`, records `turn-end`.
A follow-up request is issued at +1200 ms. Recorded event timeline (ticks):

```
activate:1    @ 596562701   A1 activated
turn-start:1  @ 596562706   A1 turn begins, calls DeactivateOnIdle()
deactivate:1  @ 596563215   +509ms  → DeactivationTimeout fired, OnDeactivateAsync ran
activate:2    @ 596563886   +1180ms → SUCCESSOR A2 activated and served the follow-up request
turn-end:1    @ 596565709   +3003ms → A1's turn body finally finished
```

- `OnDeactivateAsync` of A1 ran **2494 ms before** A1's turn drained → violates "OnDeactivateAsync
  after all in-flight turns have completed."
- Successor A2 activated **1823 ms before** A1's turn finished, and served a real request in that
  window → **two live activations for one grain id overlapped** → violates "at most one live
  activation per grain id."

The test asserts the spec-correct orderings and therefore **fails** (this is the intended
demonstration; see "New tests"). Log line
`RpcCatalog: Deactivation of grain abandonmentprobe/abandon abandoned in-flight turns after
00:00:00.5000000` confirms the abandonment branch executed.

**Secondary defect on the same path (LOW, folded in):** when the drain times out, `timeoutCts` is
already cancelled, so `grainBase.OnDeactivateAsync(reason, timeoutCts.Token).WaitAsync(timeoutCts.Token)`
(`SimpleRpcGrainContext.cs:400-402`) is invoked with an **already-cancelled** token and its
completion is **never awaited** — `WaitAsync` throws immediately and is swallowed at `:404-407`
("OnDeactivateAsync failed"). So on the stuck-turn path `OnDeactivateAsync` gets *zero* budget: a
grain that does real async cleanup there has it silently abandoned. (When the drain is fast but the
hook itself is slow, the hook does get partial time before the same cutoff — the intended bound.)

**Assessment.** `DeactivationTimeout` is a reasonable feature for bounding shutdown latency, but its
side effects break two invariants the spec states **unconditionally**, and neither `design.md` nor
the user-facing docs disclose the exception. `design.md` acknowledges only that "a turn that never
completes blocks its activation's queue forever" and that the timeout "bounds server shutdown" — it
does **not** acknowledge that the timeout permits successor/predecessor overlap or runs
`OnDeactivateAsync` over a live turn. For the stated target (a real-time game server) turns > 2 s
are unusual but not impossible (slow downstream RPC, GC pause, long computation), and `[Reentrant]`
grains with a long interleaved operation are materially more exposed.

**Options (not applied — no fix requested):**
- Do not create/activate a successor until the abandoned turn actually completes (keep the catalog
  entry, or gate successor creation on the real turn tasks, not just `Deactivated`); and/or
- provide a cancellation signal to the turn so "abandon" actually stops the work rather than letting
  it run detached; and/or
- if the overlap is deemed acceptable, **document it explicitly** in the spec and
  `Differences-from-Orleans` as a bounded exception to the two invariants, and give `OnDeactivateAsync`
  its own (non-cancelled) budget instead of the drain's leftover.

---

### F2 — LOW / INFORMATIONAL — No server-side turn or request timeout; a stuck turn blocks its activation's queue forever and the abandoned turn keeps running

`RpcConnection.ProcessRequestAsync` dispatches via `_catalog.InvokeAsync(request.GrainId, invokable)`
with **no** `CancellationToken` (`RpcConnection.cs:150`), and the turn chain has no per-turn timeout.
A turn that never completes permanently blocks all subsequent non-interleaving turns for that
activation (`design.md` acknowledges this as accepted). Note the interaction with F1: the
`DeactivationTimeout` "escape hatch" doesn't actually stop the stuck work — it detaches it — so the
grain instance and its resources live until the turn eventually completes (if ever). Client-side
request timeouts bound the *caller*, not the server-side turn. Acceptable for a minimal
implementation, but worth stating in the spec's risks alongside F1.

---

### F3 — LOW / INFORMATIONAL — Activation shares the first caller's `CancellationToken`

`EnsureActivatedAsync` captures the **first** caller's token into the single-flight `_activationTask`
(`SimpleRpcGrainContext.cs:167-173`); later racing callers pass their own tokens but await the same
task. If the first caller's token were cancelled, `OnActivateAsync` would be cancelled for *all*
waiting callers. Not currently reachable — every RPC entry point (`RpcConnection.cs:150`,
`RpcConnection.cs:410`) passes `CancellationToken.None` — so this is latent, not live. Flagged so it
isn't wired to a real per-request token later without revisiting.

---

### F4 — INFORMATIONAL — "Enqueue order" is server-arrival order, not client-send order

The spec says serial turns execute "in enqueue order." Enqueue order is the order in which
`TryBeginInvoke` takes the lock, which equals the order `RpcServer.OnDataReceived`
(`async void`, `RpcServer.cs:136`) processes datagrams — over UDP that need not match client send
order. The requirement as written is satisfied (turns run in the order enqueued), but consumers
should not read it as a client-observed FIFO guarantee. Consider a one-line clarification in the
spec/docs.

---

## Properties that were attacked and HELD (confirmed correct)

These were probed specifically and are implemented correctly:

- **Awaited `Task.Delay` / async continuations do not deadlock the queue or block other
  activations.** The chain uses `_tail.ContinueWith(…, TaskScheduler.Default).Unwrap()` with no
  `ExecuteSynchronously` (`SimpleRpcGrainContext.cs:238-244`); grain-method continuations run on the
  thread pool and no thread is held across an await. **New test
  `Slow_Async_Turn_Does_Not_Block_Other_Activations` passes**: while one non-reentrant activation
  holds a 4000 ms `Task.Delay` turn, 15 pings to 15 other activations plus an `[AlwaysInterleave]`
  probe on the busy activation all complete in < 2000 ms (measured ~well under), and the busy
  activation never observes concurrent execution of its serial method.
- **Serial guarantee holds** — two concurrent calls to one non-reentrant activation never overlap
  (max observed concurrency 1), and the chain is FIFO under the lock. (`ActivationSemanticsTests
  .Two_Slow_Calls_To_One_Activation_Never_Overlap`, and my Test 2's `slow` result == 1.)
- **Different activations run concurrently** — not serialized against each other.
- **`[Reentrant]` (class) and `[AlwaysInterleave]` (interface method) bypass the gate**, run
  genuinely concurrently, and **still count as in-flight** for drain/eviction
  (`SimpleRpcGrainContext.cs:220, 230, 250-253`). Non-opted-in grains never interleave.
- **Faulted turns do not poison the chain** — `ExecuteTurnAsync` captures exceptions into a
  `Response` and never faults the chained task (`SimpleRpcGrainContext.cs:256-272`).
- **Single-flight activation** — `Lazy` entries + `_activationTask ??=` guarantee `OnActivateAsync`
  runs exactly once under racing first calls and completes before the first turn; the
  `if (_state == Activating)` guard (`:190-193`) correctly prevents a completing activation from
  resurrecting an activation that a concurrent `Deactivate` moved to `Deactivating`.
- **Failed activation is not cached** — `GetOrCreateActivationAsync` removes the entry on activation
  exception, including a `Lazy` that cached a constructor exception (`RpcCatalog.cs:151-160`).
- **Idle eviction is atomic against new work** — `TryDeactivateIfIdle` re-checks state +
  `_inFlightTurns` + idle age under the lock and transitions to `Deactivating` in the same critical
  section (`SimpleRpcGrainContext.cs:304-321`), so a request cannot slip in after the collection
  decision; queued-but-not-started turns hold `_inFlightTurns > 0` (incremented at enqueue) and are
  therefore never evicted. `TimeSpan.Zero`/`Infinite` disables collection (`RpcCatalog.cs:57-65`).
- **"Request during deactivation → fresh successor without overlap"** holds **when the drain
  completes within `DeactivationTimeout`** — the `InvokeAsync`/`GetOrCreateActivationAsync` retry
  loops await `Deactivated` and drop the terminated entry before creating a successor
  (`RpcCatalog.cs:116-170`); `TryRemoveActivation`'s `ReferenceEquals` check never removes a
  successor. (F1 is precisely the case where the drain does *not* complete within the budget.)
- **`ConcurrentDictionary.Values` snapshot iteration** in `CollectIdleActivations` / `OnStop` is safe
  against concurrent `onDeactivated` removals; double-removal is idempotent.

---

## New tests added

Two adversarial tests plus their probe grain (isolated in new files; the reviewed files were not
modified):

- `test/Rpc/Orleans.Rpc.TestGrainInterfaces/IActivationReviewGrains.cs` — `IAbandonmentProbeGrain`.
- `test/Rpc/Orleans.Rpc.TestGrains/ActivationReviewGrains.cs` — `AbandonmentProbeGrain` (records
  activate/deactivate/turn events with timestamps in static per-key state).
- `test/Rpc/Orleans.Rpc.Tests/ActivationSemanticsReviewTests.cs`:
  1. `Turn_Outliving_DeactivationTimeout_Does_Not_Overlap_Its_Successor` — **FAILS**, demonstrating
     F1. It asserts the two spec-correct orderings (`OnDeactivateAsync` after turn drains; successor
     activates after predecessor turn finishes); both assertions fail on current code. This test is
     **intended to stay red until F1 is addressed** — it is the executable record of the finding. If
     you would prefer the suite green, it can instead be inverted into a characterization test that
     asserts the current (buggy) overlap, but that would silently pass after a real fix, so I left it
     as a failing spec-conformance test. Your call.
     *(Fix-pass note: now **green** as of `4eea4bdd7` — kept as the F1 regression test, with the
     precondition check moved before the successor request (which now correctly blocks until the
     predecessor drains) and a new assertion that `OnDeactivateAsync`'s token is not already
     cancelled at entry. A third test, `Shutdown_With_Stuck_Turn_Completes_Within_Bound`, covers
     the shutdown-wait bound that replaced the drain abandonment.)*
  2. `Slow_Async_Turn_Does_Not_Block_Other_Activations` — **PASSES**, confirming the non-blocking /
     no-thread-starvation property and the `[AlwaysInterleave]` bypass under a long serial turn.

Run them with:

```
DOTNET_ROLL_FORWARD=Major DOTNET_hostBuilder__reloadConfigOnChange=false \
  dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj -c Release \
  --filter "FullyQualifiedName~ActivationSemanticsReviewTests"
```

## Summary

The change delivers the D5 core correctly: the single-threaded turn guarantee, the reentrancy
opt-outs, the lifecycle hooks, single-flight activation, and atomic idle eviction are all
well-implemented and survive adversarial probing — including the specific "awaited `Task.Delay`
doesn't block anything" property this review was asked to verify. The one substantive finding (F1,
Medium) is that the `DeactivationTimeout` escape hatch silently breaks two spec requirements
("`OnDeactivateAsync` after in-flight turns complete" and "at most one live activation per grain id")
when a turn outlives the timeout, and this exception is undocumented. F2–F4 are low/informational.
No fixes were applied per instructions.
