# Change: Add activation semantics — serial turns, lifecycle hooks, idle eviction

## Why

ROADMAP 1.5 / CRITICAL-REVIEW-2026-07 D5: the RPC server currently dispatches concurrent requests
onto the same grain activation with no gate, never invokes `OnActivateAsync`/`OnDeactivateAsync`
(`SimpleRpcGrainContext.Activate/Deactivate` are no-ops), and never collects idle activations
(`RpcCatalog._activations` grows forever). Orleans developers will write unguarded mutable grain
state and get heisenbugs; long-running servers leak memory per unique grain id. These are the two
"dangerous omissions" that make the Orleans resemblance actively misleading.

## What Changes

- **Per-activation serial execution**: requests to one grain activation execute one turn at a
  time (a turn = the whole request, until its returned `Task` completes), via a lightweight
  task-chained work queue in `SimpleRpcGrainContext`. No Orleans scheduler port.
- **Reentrancy opt-out**: `[Reentrant]` on the grain class, or `[AlwaysInterleave]` on the
  interface method, bypasses the gate. Unlike Orleans, opted-out requests run genuinely
  concurrently (no single-threaded interleaving guarantee) — documented as a divergence.
- **Grain lifecycle**: `IGrainBase.OnActivateAsync` completes before the first request executes;
  `IGrainBase.OnDeactivateAsync` runs on idle eviction, explicit `Deactivate()`
  (`DeactivateOnIdle`), and server shutdown, after in-flight turns drain.
- **Idle activation eviction**: `RpcServerOptions.ActivationCollectionAge` (default 15 min,
  mirroring Orleans `GrainCollectionOptions.CollectionAge`) and `ActivationCollectionQuantum`
  (default 1 min) drive a periodic scan in `RpcCatalog`; idle activations are deactivated and
  removed; busy or recently-used activations are not. At most one live activation per grain id —
  a replacement activation is only created after the predecessor's deactivation completes.
- Known interaction: `RetryCorrelationTests` relied on the pre-D5 concurrent dispatch (per its
  own doc comment); `RetryProbeGrain` becomes `[Reentrant]` as that comment prescribes.

## Impact

- Affected specs: **new capability** `rpc-activation-semantics`
- Affected code:
  - `src/Rpc/Orleans.Rpc.Server/SimpleRpcGrainContext.cs` — work queue, state machine, lifecycle
  - `src/Rpc/Orleans.Rpc.Server/RpcCatalog.cs` — single-flight activation, eviction timer, shutdown drain
  - `src/Rpc/Orleans.Rpc.Server/RpcConnection.cs` — route invocation through the activation's turn queue
  - `src/Rpc/Orleans.Rpc.Abstractions/Configuration/RpcServerOptions.cs` — collection options
  - `test/Rpc/Orleans.Rpc.Tests/` — new `ActivationSemanticsTests`; `RetryProbeGrain` marked `[Reentrant]`
- Out of scope (unchanged): the dead `IAsyncEnumerable` server path (ROADMAP 1.8 will rework it);
  persistence/reminders/streams/transactions remain deliberately absent per D5.
