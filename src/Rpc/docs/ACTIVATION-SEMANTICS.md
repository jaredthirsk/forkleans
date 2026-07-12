# Activation Semantics

*Implemented by openspec change `add-activation-semantics` (ROADMAP 1.5 / CRITICAL-REVIEW D5),
July 2026. The authoritative requirements live in `openspec/specs/rpc-activation-semantics/`.*

The Granville RPC server provides the Orleans activation guarantees that matter for grain-code
correctness — without porting the Orleans scheduler. This page is the contract; the
"Divergences from Orleans" section at the bottom is the honest list of where behavior differs.

## Per-activation turn-based execution

Requests targeting the same grain activation execute **one turn at a time, in enqueue order**
(the order the server admits requests — over UDP that need not match the client's send order).
A turn is the entire request: the next turn does not start until the `Task` returned by the
previous request's grain method has completed. You can write single-writer grain code — mutable
fields, no locks — exactly as you would in Orleans:

```csharp
public class ScoreGrain : Grain, IScoreGrain
{
    private int _score; // safe: only one turn runs at a time

    public Task<int> Add(int points) => Task.FromResult(_score += points);
}
```

Requests to *different* activations are never serialized against each other. A faulted turn
does not poison the queue — queued requests behind it still run.

### Opting out of the gate

- `[Reentrant]` on the grain class: all requests to the activation run without the gate.
- `[AlwaysInterleave]` on a grain **interface method**: that method runs without the gate even
  on a non-reentrant grain (useful for cheap read probes alongside long-running calls).

Opted-out requests still count as in-flight work: they hold off idle collection and are drained
before `OnDeactivateAsync` runs.

> **Divergence:** in Orleans, reentrant calls *interleave at await points* but still execute on
> a single-threaded scheduler. Granville RPC has no such scheduler, so opted-out calls run
> **genuinely concurrently** on thread-pool threads. `[Reentrant]`/`[AlwaysInterleave]` grain
> code must be thread-safe (use `Interlocked`, immutable snapshots, etc.).

### Deadlock note

As in Orleans, a non-reentrant activation that (transitively) calls back into itself deadlocks:
the inner call queues behind the outer turn forever. The client-side request timeout is the
backstop.

## Lifecycle hooks

For grain instances implementing `IGrainBase` (which includes every `Grain` subclass):

- `OnActivateAsync(CancellationToken)` runs **exactly once per activation** and completes
  before the activation's first request turn — even when multiple first requests race.
- If `OnActivateAsync` throws, the activation is discarded: the pending request(s) fail with
  the activation error, and the next request attempts a fresh activation.
- `OnDeactivateAsync(DeactivationReason, CancellationToken)` runs once per activation, after
  in-flight turns drain, on all three deactivation triggers:
  - **idle collection** (`DeactivationReasonCode.ActivationIdle`),
  - **explicit deactivation** — `DeactivateOnIdle()` / `IGrainContext.Deactivate`
    (`ApplicationRequested`),
  - **server shutdown** (`ShuttingDown`), where the host stop waits for the hooks.

At most one live activation exists per grain id: while an activation is deactivating, a new
request for the same grain id waits for its `OnDeactivateAsync` to complete and is then served
by a fresh activation (fresh in-memory state, `OnActivateAsync` again). It is never rejected.

## Idle activation collection

Activations idle (no in-flight or queued turns) longer than
`RpcServerOptions.ActivationCollectionAge` are deactivated and removed by a periodic scan.
Every executed turn resets the idle clock; busy activations are never collected.

```csharp
rpcServer.Services.Configure<RpcServerOptions>(options =>
{
    options.ActivationCollectionAge = TimeSpan.FromMinutes(5);       // default 15 min
    options.ActivationCollectionQuantum = TimeSpan.FromSeconds(30);  // scan interval, default 1 min
    options.DeactivationTimeout = TimeSpan.FromSeconds(2);           // see below, default 2 s
});
```

- Defaults mirror Orleans `GrainCollectionOptions` (`CollectionAge` 15 min, quantum 1 min).
- Set `ActivationCollectionAge` to `TimeSpan.Zero` or `Timeout.InfiniteTimeSpan` to disable
  collection.
- `DeactivationTimeout` bounds the server-shutdown wait for activations to finish deactivating —
  so a stuck request cannot block server shutdown — and is the point at which
  `OnDeactivateAsync`'s `CancellationToken` is signalled. It never abandons work: an in-flight
  turn or a hook that outlives the budget is logged and waited for, so `OnDeactivateAsync` still
  runs only after in-flight turns complete and a successor activation can never overlap either
  (stuck work therefore delays the next activation of that grain id indefinitely; the
  client-side request timeout is the caller's backstop). It is deliberately much shorter than
  Orleans' 30-second default: an RPC game server has no durable state to flush.

## Divergences from Orleans (summary)

| Area | Orleans | Granville RPC |
|---|---|---|
| Non-reentrant execution | single-threaded turns | same guarantee (serial turns) |
| `[Reentrant]`/`[AlwaysInterleave]` | interleaved but single-threaded | fully concurrent — grain code must be thread-safe |
| `[MayInterleave]`, call-chain reentrancy | supported | not supported |
| `DelayDeactivation` | supported | `NotSupportedException` |
| Per-class collection age | `ClassSpecificCollectionAge` | server-wide `ActivationCollectionAge` only |
| Deactivation bound | 30 s default, whole deactivation | 2 s default (`DeactivationTimeout`) — bounds the shutdown wait and signals the `OnDeactivateAsync` token; neither turns nor the hook are ever abandoned |
| Persistence, reminders, pub/sub streams, transactions | supported | out of scope for RPC mode |
| `IAsyncEnumerable<T>` grain methods | pull-based enumeration, single-threaded interleaving | same pull model over unary RPC calls; polls are `[AlwaysInterleave]` turns, so the streaming producer runs **genuinely concurrently** with serial turns (guard shared state). An actively-polled stream counts as activity for idle collection; deactivation disposes enumerators after the turn drain, before `OnDeactivateAsync`. See [ASYNC-ENUMERABLE-STREAMING.md](ASYNC-ENUMERABLE-STREAMING.md) |

See also [Differences-from-Orleans.md](Differences-from-Orleans.md) (service registration and
DI coexistence) and [CONNECTION-RESILIENCE.md](CONNECTION-RESILIENCE.md) (client reconnection).
