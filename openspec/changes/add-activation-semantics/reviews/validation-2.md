Fix commits: 4173c7b62..49f9827ec

# Adversarial validation — add-activation-semantics (validation-2)

**Date:** 2026-07-10
**Reviewer:** Claude (Opus 4.8, xhigh) — fresh review of the validation-1 fix pass
**Scope:** re-verify every validation-1 disposition, check the fixes for regressions, and do an
independent race-hunt of the post-fix activation queue.

## Dispositions (fix pass, 2026-07-10, Fable 5)

V2-1 was independently re-verified before any change: the reviewer's probe test failed on
pre-fix HEAD exactly as reported (successor `activate-start` +161 ms after `deactivate-start`
with the 150 ms hook budget; predecessor `deactivate-end` ~240 ms later — a real overlap
window), and went green on the fix.

| Finding | Disposition |
|---|---|
| **V2-1** (Low–Medium — a hook outliving `DeactivationTimeout` is abandoned; a successor activation overlaps the still-running detached hook) | **Fixed** (`4173c7b62`), taking the review's first option: the hook is treated exactly like the drain. `DeactivationTimeout` still cancels the hook's `CancellationToken` at the budget (cooperative hurry-up, fresh per-hook budget as before), but the wait is never abandoned — past the budget the timeout is logged and `DeactivateCoreAsync` awaits the hook task unbounded, so `Deactivated` completes and the catalog entry is removed only after `OnDeactivateAsync` actually finishes. A successor therefore cannot be created until then (the existing `InvokeAsync`/`GetOrCreateActivationAsync` retry loops need no change). Bounded shutdown is unaffected: it comes from `RpcCatalog.OnStop`'s `WaitAsync`, whose log wording now covers slow hooks as well as stuck turns. The reviewer's probe test is committed as the V2-1 regression test (red pre-fix, green post-fix). |
| **F1 disposition wording** ("unconditionally" overstated) | **Resolved by making the claim true** rather than softening it: with V2-1 fixed there is no remaining abandonment path, so `design.md`'s "hold unconditionally" is now accurate. Docs/spec/ROADMAP updated (`49f9827ec`) to the new semantics — `DeactivationTimeout` bounds the shutdown wait and *signals* the hook token; nothing is abandoned — including a new spec scenario for the slow-hook case, a `design.md` risk note that a never-completing hook (like a never-completing turn) delays the successor indefinitely (the accepted validation-1 F2 stance), and the `RpcServerOptions` XML doc. |
| **F3 latent note** (a future cancelable caller token would make `GetOrCreateActivationAsync`'s catch-all evict a healthy in-progress shared activation) | **Hardened** (`23d711343`): the removal now skips the case where the exception is only the caller's own wait-cancellation (`catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)` rethrows without evicting). Still unreachable end-to-end today — every RPC entry point passes `CancellationToken.None`, and the catalog is internal with no `InternalsVisibleTo`, so no test can exercise it; verified by reasoning plus full-suite regression. Residual (accepted): if `OnActivateAsync` itself fails with a cancellation *and* the caller's token happens to be cancelled in the same race, the failed entry lingers until the next request removes it — one extra failed call, no invariant impact. |

Re-verification after the fix: full `test/Rpc/Orleans.Rpc.Tests` suite = **88 tests: 84 passed,
1 skipped, 3 failed** — the 3 failures are exactly the known pre-existing
`ReconnectionAdversarialTests` failures (untracked file, fail identically on clean HEAD,
ROADMAP 1.3, unrelated). All `ActivationSemanticsTests`, both committed review suites
(including the F1 regression test, the shutdown-bound test, and the now-green V2-1 test), and
`RetryCorrelationTests` pass. No regressions.

## Fix commits reviewed

Per the `Fix commits: 4eea4bdd7..ca80c5d6d` note atop `validation-1.md`, plus the disposition
commit:

- `4eea4bdd7` fix(rpc): never abandon in-flight turns on deactivation (validation-1 F1, F3) — the
  only behavioral change (`SimpleRpcGrainContext.cs`, `RpcCatalog.cs`, `RpcServerOptions.cs`) plus
  the review tests/grain.
- `ca80c5d6d` docs(rpc): DeactivationTimeout bounds hook + shutdown wait, never the drain —
  `design.md`, `spec.md`, `tasks.md`, `ACTIVATION-SEMANTICS.md`, `RpcServerOptions` XML doc, ROADMAP.
- `50f50cad3` docs(openspec): validation-1 dispositions.

## Verdict up front

The core of the F1 fix is **correct and verified**: the deactivation drain no longer abandons
in-flight turns, so the originally-reported overlap (a *turn* outliving the budget) is genuinely
closed — I confirmed the regression test fails on the pre-fix commit and passes on the fix. F3 and
F4 verify. F2 is honestly documented.

**However, one disposition claim does not fully hold.** `design.md` now states that "at most one
live activation per grain id" and "OnDeactivateAsync after in-flight turns" hold **unconditionally**.
They do not: the fix moved the timeout from the whole deactivation onto the `OnDeactivateAsync`
**hook**, and the hook-timeout path still abandons a slow `OnDeactivateAsync`, completes
`Deactivated`, removes the catalog entry, and lets a successor activation overlap the still-running
(detached) hook. This is the *same* invariant F1 was about, on a narrower trigger. New finding
**V2-1** (Low–Medium), reproduced with a test.

---

## Disposition verification

### F1 (Medium) — claimed **Fixed** (`4eea4bdd7`) → **Fix verified; "unconditionally" claim is inaccurate (see V2-1)**

**The fix is real.** `DeactivateCoreAsync` (`SimpleRpcGrainContext.cs:365-435`) no longer wraps the
whole deactivation in a `CancelAfter(_deactivationTimeout)` CTS. The drain is now
`await Task.WhenAll(drainTail, drained).WaitAsync(_deactivationTimeout)`, and on `TimeoutException`
it **logs and then `await drainWork` unbounded** (`:394-405`) — in-flight turns are waited for, never
abandoned. Because `Deactivated` therefore completes only after turns finish, no successor can be
created until the predecessor's turns actually drain. `RpcCatalog.OnStop` (`RpcCatalog.cs:105-121`)
bounds only its *wait* (`WaitAsync(shutdownWait, …)`, catching `TimeoutException`); an activation
abandoned by that wait stays `Deactivating` (its `Deactivated` never completes), so no successor is
created for it — verified by reasoning and by the new `Shutdown_With_Stuck_Turn_Completes_Within_Bound`
test. The folded-in secondary defect (hook getting the drain's already-cancelled token) is fixed:
`OnDeactivateAsync` now runs under a **fresh** `hookCts` (`:411-412`).

**Test genuinely guards the fix.** I reverted only the two behavioral files to the pre-fix commit
(`git checkout 593f4d1ef -- SimpleRpcGrainContext.cs RpcCatalog.cs`), kept the current tests, and ran
`Turn_Outliving_DeactivationTimeout_Does_Not_Overlap_Its_Successor`:

- **Pre-fix: FAILS** with `OnDeactivateAsync (t=…087) ran BEFORE the in-flight turn drained
  (t=…585) — DeactivationTimeout abandoned a live turn`.
- **Post-fix (HEAD): PASSES.**

So the regression test is a true guard, not a tautology. (Files were restored to HEAD afterward;
`git status` clean.) The test was also correctly extended to assert the hook's fresh-budget token
(`DeactivateTokenCancelledAtEntry["abandon:1"] == false`).

**The inaccuracy** is only in the strength of the doc claim — see V2-1. The turn-drain case that F1
actually reported is closed.

### F2 (Low/info — no server-side turn timeout) — claimed **Accepted + documented** → **Verified**

`design.md` Risks now states plainly that a never-completing turn blocks its activation's queue
forever, and — a genuinely new consequence of the F1 fix, correctly called out — that the unbounded
drain "also delays any successor activation for that grain id indefinitely," with "no mechanism that
*stops* stuck work; `DeactivationTimeout` only stops shutdown from waiting on it." That is an honest
description of the post-fix behavior. Accepting it for the minimal implementation is consistent with
the original design stance. OK.

### F3 (Low) — claimed **Fixed** (`4eea4bdd7`) → **Verified (with a minor latent note)**

`EnsureActivatedAsync` (`SimpleRpcGrainContext.cs:167-182`) no longer threads any caller token into
the shared `_activationTask`; `ActivateCoreAsync` calls `OnActivateAsync(CancellationToken.None)`
(`:193`). A caller's token now bounds only that caller's wait via `activationTask.WaitAsync(token)`.
Cancelling one caller can no longer cancel `OnActivateAsync` for all racing callers — the reported
hazard is structurally gone.

Minor latent note (not a regression, not reachable today): if a genuinely cancelable token were ever
passed to `InvokeAsync`/`GetOrCreateActivationAsync` (the future scenario F3 hardens against), a
caller-cancellation now throws `OperationCanceledException` out of `EnsureActivatedAsync`, and
`GetOrCreateActivationAsync`'s `catch { _activations.TryRemove(...); throw; }` (`RpcCatalog.cs:169-172`)
would evict a *healthy, in-progress* shared activation that other callers are still awaiting —
enabling a fresh successor to coexist with it. Every RPC entry point passes `CancellationToken.None`
today (`RpcConnection.cs:150`, `:410`), so this is inert; flagged only so the removal-on-cancel path
is revisited alongside any future per-request token, since it sits in the same code the F3 fix is
meant to future-proof.

### F4 (info — "enqueue order" wording) — claimed **Fixed by documentation** → **Verified**

`spec.md:8` now reads "Enqueue order is the order in which the server admits requests (server arrival
order…"; `ACTIVATION-SEMANTICS.md:12-13` adds "over UDP that need not match the client's send order."
Clear.

---

## New finding

### V2-1 — LOW–MEDIUM — The successor-overlap invariant is **not** unconditional: a slow `OnDeactivateAsync` (hook outliving `DeactivationTimeout`) is abandoned, and a successor activation overlaps the still-running detached hook

**Spec requirement violated** (`spec.md`, "At most one live activation SHALL exist per grain id"):

> "the successor's `OnActivateAsync` starts only after the predecessor's `OnDeactivateAsync`
> completed."

**Root cause.** The F1 fix left `DeactivationTimeout` bounding the `OnDeactivateAsync` hook
(`SimpleRpcGrainContext.cs:407-423`): `hookCts.CancelAfter(_deactivationTimeout)`, then
`await grainBase.OnDeactivateAsync(reason, hookCts.Token).WaitAsync(hookCts.Token)`. If the hook runs
longer than the budget (and doesn't observe the token — real cleanup often won't), `WaitAsync` throws
`OperationCanceledException`, which is caught and logged (`:419-422`). Execution then falls to the
`finally` (`:425-434`): state → `Deactivated`, `_deactivatedTcs.TrySetResult()`, and
`_onDeactivated` → `RpcCatalog.TryRemoveActivation` removes the entry — **while the hook is still
running detached.** The next request takes the fresh-`Lazy` path and activates a successor that
overlaps the live predecessor hook. This is the same class of violation as F1, now triggered by a
slow *hook* instead of a slow *turn*.

Unlike the shutdown path (which correctly keeps a stuck activation `Deactivating` so no successor is
possible), the idle-collection / `DeactivateOnIdle` hook-timeout path completes `Deactivated` and
removes the entry, so a successor *is* created. `design.md`'s "hold unconditionally" and the shutdown
risk bullet (which only discusses process-exit) do not cover this running-server case.

**Failure scenario (reproduced).** New test
`ActivationSemanticsReview2Tests.Hook_Outliving_DeactivationTimeout_Does_Not_Overlap_Successor_Activation`:
`LifecycleProbeGrain` (existing) sleeps 400 ms in `OnDeactivateAsync` (ignoring the token, like
non-cooperative cleanup); `DeactivationTimeout = 150 ms`; idle collection disabled; `DeactivateSelf()`
then a follow-up request. Recorded timeline (ticks):

```
activate-start       @ 600466074   A1 OnActivateAsync
activate-end         @ 600466275
deactivate-start     @ 600466308   A1 OnDeactivateAsync begins
activate-start       @ 600466467   A2 OnActivateAsync begins  (+159ms: 150ms hook budget → abandoned)
activate-end         @ 600466668   A2 fully activated and serving requests
deactivate-end       @ 600466709   A1 OnDeactivateAsync finally completes (~400ms)
```

A2 activated **and finished activating** (and served an `IncrementCounter`) entirely before A1's
`OnDeactivateAsync` completed — a ~242 ms window of two live instances for one grain id. The test
asserts `secondActivateStart >= deactivateEnd` and therefore **fails**, documenting the finding.

**Assessment / severity.** Lower probability than F1: it needs `OnDeactivateAsync` to run ≥
`DeactivationTimeout` (default 2 s), and the design explicitly expects fast hooks ("an RPC game
server has no durable state to flush"). But it is reachable on a running server (idle collection or
`DeactivateOnIdle`) whenever a grain does non-trivial async cleanup (flush to a downstream, notify
observers), and the consequence is real: a fresh instance serves requests while the previous
instance's cleanup is still executing, which can duplicate side effects or act on half-torn-down
state. Net: the F1 fix closed the high-probability path and should be credited; the **"unconditionally"
claim overstates the result** and the narrow hook path is a genuine residual.

**Options (not applied — reporting only):**
- Treat the hook like the drain: don't abandon it on the non-shutdown path — keep the activation
  `Deactivating` (entry retained, `Deactivated` incomplete) until `OnDeactivateAsync` truly finishes,
  so a successor can't be created until then (accepts F2's "slow hook delays the successor" exposure,
  which is already the accepted stance for slow turns — and makes the invariant actually
  unconditional). Bounded shutdown already comes from `OnStop`'s wait, not from abandoning the hook.
- Or, if the hook timeout is deliberately kept, **soften the docs**: state that a hook outliving
  `DeactivationTimeout` is abandoned and *can* let a successor overlap the detached hook — i.e. the
  "at most one live activation" invariant is bounded by fast hooks, not unconditional — and mirror
  that in the spec (its shutdown scenario currently describes only the well-behaved case).

---

## Regression check (the fixes themselves)

Full `test/Rpc/Orleans.Rpc.Tests` suite (built from source via ProjectReference, so it exercises the
fix): **88 tests → 83 passed, 1 skipped, 4 failed.** Of the 4 failures, **3 are the known
pre-existing `ReconnectionAdversarialTests`** (untracked file, fail identically on clean HEAD,
ROADMAP 1.3, unrelated) and **1 is my new V2-1 probe** (intentional). Excluding my probe, the suite
is exactly the state the fix pass claimed: 83 pass / 1 skip / 3 pre-existing fail. Specifically green:
all 11 `ActivationSemanticsTests`, `RetryCorrelationTests`, and all 3 committed
`ActivationSemanticsReviewTests` (including the now-green F1 regression test and the shutdown-bound
test). **No regressions attributable to the fix pass.**

(Same harness constraint as validation-1: run with `DOTNET_hostBuilder__reloadConfigOnChange=false`
and `DOTNET_ROLL_FORWARD=Major` — the machine's inotify instance limit is near-exhausted by unrelated
services.)

## Independent race-hunt of the post-fix queue (attacked, held up)

- **Unbounded drain re-await.** After `WaitAsync(_deactivationTimeout)` throws `TimeoutException`, the
  code `await drainWork` (the same `WhenAll`) — a task may be awaited twice; correct, no double-throw
  (the second await just observes completion). `drainTail` (chain tail, never faults) and `drained`
  (a `TrySetResult`-only TCS) can't fault `WhenAll`. OK.
- **`_deactivationTimeout == Timeout.InfiniteTimeSpan`** (when `DeactivationTimeout <= 0`):
  `WaitAsync(Infinite)` waits without timeout, `hookCts.CancelAfter(Infinite)` disables the hook
  timer, `OnStop` uses an infinite `shutdownWait`. Internally consistent (0 = "never abandon /
  wait forever"). OK.
- **State machine.** The `Active`-guard in `ActivateCoreAsync` (`:199-202`) still prevents a
  completing activation from resurrecting one a concurrent `Deactivate` moved to `Deactivating`.
  `TryDeactivateIfIdle` (`:313-330`) still atomically checks state + `_inFlightTurns` + idle age
  under the lock. `TryBeginInvoke` still increments `_inFlightTurns` under the lock before releasing,
  so idle collection can't race a just-admitted turn. Unchanged and still correct.
- **Turn serialization / non-blocking.** Chain construction is unchanged; the committed
  `Slow_Async_Turn_Does_Not_Block_Other_Activations` and `Two_Slow_Calls…` still pass — an awaited
  `Task.Delay` neither deadlocks the queue nor blocks other activations, and `[Reentrant]` /
  `[AlwaysInterleave]` still bypass the gate while counting as in-flight.
- **Successor bookkeeping.** `InvokeAsync` / `GetOrCreateActivationAsync` retry loops and
  `TryRemoveActivation`'s `ReferenceEquals` guard are unchanged; a successor is never mistakenly
  removed. The only way to get two live activations is V2-1 (hook abandoned) — not the turn path.

## New test added

- `test/Rpc/Orleans.Rpc.Tests/ActivationSemanticsReview2Tests.cs` —
  `Hook_Outliving_DeactivationTimeout_Does_Not_Overlap_Successor_Activation` (reuses the existing
  `LifecycleProbeGrain`; no new grain needed). **Currently red**, as the executable record of V2-1;
  it will go green if the hook-timeout path is changed to not abandon the hook (or is otherwise made
  to hold the invariant). If you'd rather keep the suite green pending a decision, it can be marked
  `Skip` with a pointer to this finding.
  *(Fix-pass note: now **green** as of `4173c7b62` — committed as the V2-1 regression test; the
  hook path was changed to not abandon the hook, exactly the first option above.)*

## Summary

F1's reported defect (turn outliving the timeout → successor overlap + `OnDeactivateAsync` over a
live turn) is **fixed and correctly guarded by a regression test**; F2/F3/F4 dispositions verify; no
regressions. The one thing that does not hold up is the strength of the claim: the "at most one live
activation" invariant is **not unconditional** — the fix relocated the abandonment from the turn
drain to the `OnDeactivateAsync` hook, and a hook outliving `DeactivationTimeout` on a running server
still lets a successor overlap the detached hook (V2-1, Low–Medium, reproduced). Recommend either
making the hook path hold the invariant (don't abandon it; keep the entry `Deactivating`) or
softening the "unconditionally" wording in `design.md`/spec to state the bound. Nothing else in the
post-fix queue failed adversarial probing.
