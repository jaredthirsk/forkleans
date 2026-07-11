# Design — add-activation-semantics

## Context

The RPC server bypasses Orleans' activation machinery entirely: `RpcCatalog` builds a
`SimpleRpcGrainContext` per grain id and `RpcConnection.ProcessRequestAsync` executes deserialized
invokables against it directly. There is no scheduler, no lifecycle, no collection. Orleans'
semantics are the reference (per CLAUDE.md), but the implementation must stay minimal — no
`ActivationTaskScheduler`/`WorkItemGroup` port.

## Goals / Non-Goals

- Goals: serial turns per activation; `[Reentrant]`/`[AlwaysInterleave]` opt-out; lifecycle hooks
  actually invoked; bounded activation lifetime via idle collection; at most one live activation
  per grain id.
- Non-Goals: Orleans' single-threaded *interleaving* scheduler (reentrant = fully concurrent
  here); call-chain reentrancy detection (`AllowCallChainReentrancy`); `[MayInterleave]`
  predicates; per-class collection-age overrides; activation rebalancing/migration; gating the
  dead `IAsyncEnumerable` path (reworked wholesale in ROADMAP 1.8).

## Decisions

- **Turn queue = task chain, not a scheduler.** `SimpleRpcGrainContext` keeps a `_tail` task;
  each non-interleaving request chains `prev.ContinueWith(work)` under a lock. A turn is the whole
  request (until its `Task` completes) — for non-reentrant grains this matches Orleans; there is
  no await-point interleaving because there is no custom scheduler. Faulted turns never poison
  the chain (the chain stores a non-throwing continuation).
- **Reentrancy detection from existing Orleans attributes.** `[Reentrant]` read off the grain
  class at context construction; `[AlwaysInterleave]` read off the invokable's interface
  `MethodInfo` (cached in a static `ConcurrentDictionary<MethodInfo, bool>`). No new RPC-specific
  attribute: the Orleans ones express exactly the intended contract and keep grain code portable.
  Interleaved requests still count as in-flight work (they hold off eviction and are drained
  before `OnDeactivateAsync`) — they just skip the chain.
- **Lifecycle via `IGrainBase`.** `GrainInstance` is cast to `IGrainBase` (both `Grain`
  subclasses and POCO grains implement it); non-`IGrainBase` instances skip hooks. Activation is
  single-flight: `RpcCatalog._activations` stores `Lazy<SimpleRpcGrainContext>` entries;
  the winner runs `OnActivateAsync` once, all callers await it. If `OnActivateAsync` throws, the
  entry is removed and the exception propagates to every waiting request; the next request
  attempts a fresh activation (Orleans behavior).
- **Activation state machine.** `Active → Deactivating → Deactivated` (plus `Activating` before
  first use and `Invalid` on activation failure), transitions under a private lock.
  `TryEnqueue`/`TryBeginInterleavedTurn` fail when not `Active`; `RpcCatalog.GetOrCreateActivationAsync`
  then awaits the old context's `Deactivated` task, removes the entry, and retries — this is what
  guarantees "at most one live activation per grain id" and "no overlap between a dying
  activation's `OnDeactivateAsync` and its successor's `OnActivateAsync`".
- **Deactivation drains, then hooks.** `BeginDeactivation(reason)` transitions state, then
  awaits the queue tail plus outstanding interleaved turns (idle-TCS signalled when the in-flight
  count reaches zero), then runs `OnDeactivateAsync`, then completes `Deactivated`. Used by all
  three triggers: idle collection, `IGrainContext.Deactivate()` (i.e. `DeactivateOnIdle()`), and
  server shutdown (which awaits all `Deactivated` tasks, replacing the old fixed
  `Task.Delay(100)`).
- **Deactivation never abandons work; `DeactivationTimeout` bounds only the shutdown wait**
  *(revised twice: the validation-1 fix pass stopped abandoning in-flight turns — the original
  design abandoned the whole deactivation after the timeout, letting a successor overlap the
  still-running predecessor and running `OnDeactivateAsync` over an in-flight turn (F1) — and
  the validation-2 fix pass stopped abandoning the `OnDeactivateAsync` hook, which had the same
  successor-overlap consequence on a narrower trigger (V2-1))*. Neither in-flight turns nor the
  hook are ever abandoned — work outliving the budget is logged and waited for, so "at most one
  live activation per grain id" and "`OnDeactivateAsync` after in-flight turns" hold
  unconditionally. `DeactivationTimeout` is (a) the point at which the `OnDeactivateAsync`
  hook's `CancellationToken` is signalled — a fresh budget per hook, a cooperative hurry-up, not
  an abandonment — and (b) the bound on the catalog's shutdown *wait*: on server stop,
  `RpcCatalog` stops waiting after the budget and shutdown proceeds; an activation abandoned by
  that wait stays `Deactivating` forever (its `Deactivated` task never completes), so no
  successor can be created — its stuck turn or hook runs until process exit.
- **Eviction scan in `RpcCatalog`, options on `RpcServerOptions`.** New
  `ActivationCollectionAge` (default 15 min) and `ActivationCollectionQuantum` (default 1 min)
  mirror Orleans `GrainCollectionOptions` defaults; `TimeSpan.Zero` or `Timeout.InfiniteTimeSpan`
  age disables collection. A `PeriodicTimer` loop started at `RuntimeStart` calls
  `TryDeactivateIfIdle(age)` per activation — an atomic check (state `Active`, zero in-flight
  turns, `Environment.TickCount64 - lastActivity >= age`) that transitions to `Deactivating` so
  no request can slip in after the decision. Last-activity updates on turn enqueue and completion.
- Alternatives considered: `SemaphoreSlim(1,1)` gate (no FIFO guarantee, harder drain
  accounting); `Channel<T>` + pump loop per activation (an always-running pump per activation is
  more machinery than a task chain for the same guarantee); putting collection options in a new
  options class (rejected — `RpcServerOptions` is the established server-wide home).

## Risks / Trade-offs

- Serial turns change observable timing for existing consumers that (knowingly or not) relied on
  concurrent dispatch → semantic *fix*, but `RetryCorrelationTests` is known-affected and its own
  doc comment prescribes the remedy (mark `RetryProbeGrain` `[Reentrant]`).
- Reentrant grains lose Orleans' single-thread guarantee → documented divergence in the spec and
  in `src/Rpc/docs/`; grain authors opting into `[Reentrant]` must write thread-safe state.
- A turn that never completes blocks its activation's queue forever (no server-side turn or
  request timeout — `RpcConnection` dispatches with no `CancellationToken`), and since the
  deactivation drain never abandons turns, it also delays any successor activation for that
  grain id indefinitely. The same applies to an `OnDeactivateAsync` hook that ignores its
  cancellation token and never completes (validation-2 V2-1 fix: the hook is signalled at
  `DeactivationTimeout` but waited for, not abandoned). There is no mechanism that *stops* stuck
  work; `DeactivationTimeout` only stops shutdown from waiting on it. Same exposure as Orleans
  without `ResponseTimeout` enforcement; client-side request timeouts still bound the caller.
  Accepted for the minimal implementation (validation-1 F2).
- On shutdown, an activation whose drain or hook outlives `DeactivationTimeout` races process
  exit: the catalog abandons the wait, so `OnDeactivateAsync` may not get to run (or finish)
  before the process dies. Bounded shutdown and guaranteed hooks are mutually exclusive when a
  turn is stuck; the spec's shutdown scenario describes the well-behaved case.
- Long-lived `IAsyncEnumerable` streams hold no in-flight count, so a streaming activation could
  be evicted mid-stream → path is dead code today (no client entry point); ROADMAP 1.8 owns it.

## Migration Plan

No wire-protocol change; server-only behavior change. Rollback = revert the commits. Grains that
need the old concurrent behavior add `[Reentrant]`.

## Open Questions

None blocking.
