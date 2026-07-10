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
