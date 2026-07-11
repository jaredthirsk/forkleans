# Tasks — add-activation-semantics

## 1. Per-activation serial execution

- [x] 1.1 Add activation state machine + task-chained turn queue to `SimpleRpcGrainContext`
      (enqueue under lock; faulted turns don't poison the chain; in-flight counting).
- [x] 1.2 Reentrancy resolution: `[Reentrant]` on grain class at construction;
      `[AlwaysInterleave]` on interface method (cached); interleaved turns bypass the chain but
      count as in-flight.
- [x] 1.3 Route `RpcConnection.ProcessRequestAsync` invocation through the activation's turn API.

## 2. Lifecycle

- [x] 2.1 Single-flight activation in `RpcCatalog` (`Lazy` entries); `OnActivateAsync` completes
      before first turn; failed activation removed and error propagated.
- [x] 2.2 `BeginDeactivation`: drain queued + interleaved turns, run `OnDeactivateAsync`,
      complete `Deactivated`; wire `IGrainContext.Deactivate` to it.
- [x] 2.3 Server shutdown awaits all activations' `Deactivated` (replace `Task.Delay(100)`).
- [x] 2.4 Catalog retry loop: deactivating entry → await `Deactivated`, remove, create successor
      (no overlap, at most one live activation per grain id).

## 3. Idle eviction

- [x] 3.1 Add `ActivationCollectionAge` / `ActivationCollectionQuantum` to `RpcServerOptions`
      (Orleans-mirroring defaults; `Zero`/Infinite disables).
- [x] 3.2 Periodic scan in `RpcCatalog` with atomic `TryDeactivateIfIdle` (state + in-flight +
      idle-age check under the activation lock); last-activity updated per turn.

## 4. Tests

- [x] 4.1 Interleaving: two slow calls to one activation never overlap; different activations
      overlap; faulted turn doesn't poison the queue.
- [x] 4.2 Reentrancy: `[Reentrant]` grain overlaps; `[AlwaysInterleave]` method overlaps on a
      non-reentrant grain.
- [x] 4.3 Lifecycle: `OnActivateAsync` before first call (once, under racing first calls);
      `OnDeactivateAsync` on shutdown; failed activation not cached.
- [x] 4.4 Eviction: idle activation evicted (fresh state + re-activation on next call);
      activation under load not evicted.
- [x] 4.5 Mark `RetryProbeGrain` `[Reentrant]` per its D5 doc comment; suite green.

## 5. Docs

- [x] 5.1 Document turn semantics, opt-outs, lifecycle, eviction, and the reentrant-concurrency
      divergence from Orleans in `src/Rpc/docs/`; update ROADMAP 1.5.

## 6. validation-1 fix pass

- [x] 6.1 F1: deactivation never abandons in-flight turns — the drain is unbounded (logged past
      the budget); `DeactivationTimeout` now bounds the `OnDeactivateAsync` hook (own fresh
      budget, fixing the already-cancelled-token defect) and the catalog's shutdown wait.
      Validator's `Turn_Outliving_DeactivationTimeout_Does_Not_Overlap_Its_Successor` green;
      new `Shutdown_With_Stuck_Turn_Completes_Within_Bound` test.
- [x] 6.2 F3: the single-flight activation task no longer captures the first caller's
      cancellation token; a caller's token bounds only that caller's wait.
- [x] 6.3 F2 (no server-side turn timeout; stuck work is never stopped) and F4 (enqueue order =
      server arrival order) documented in `design.md` risks and the spec delta.

## 7. validation-2 fix pass

- [x] 7.1 V2-1: the `OnDeactivateAsync` hook is never abandoned — `DeactivationTimeout` signals
      the hook's token and logs, then the deactivation waits for the hook to actually finish, so
      "at most one live activation per grain id" holds unconditionally (previously a hook
      outliving the budget was detached and a successor could overlap it). Shutdown stays
      bounded by `RpcCatalog.OnStop`'s wait. Validator's
      `Hook_Outliving_DeactivationTimeout_Does_Not_Overlap_Successor_Activation` green
      (red pre-fix); docs/spec/ROADMAP updated to the "signalled, never abandoned" wording.
- [x] 7.2 F3 latent note: `GetOrCreateActivationAsync` no longer evicts the shared in-progress
      activation when only the caller's wait was cancelled (unreachable today — every entry
      point passes `CancellationToken.None` — guarded for any future per-request token).
