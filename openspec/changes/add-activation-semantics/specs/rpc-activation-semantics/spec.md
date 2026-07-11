# rpc-activation-semantics — delta

## ADDED Requirements

### Requirement: Requests to a single grain activation SHALL execute serially, one turn at a time

The RPC server SHALL execute requests targeting the same grain activation one at a time, in
enqueue order. Enqueue order is the order in which the server admits requests (server arrival
order); over UDP this need not match the order the client sent them, so it is not a
client-observed FIFO guarantee. A turn is the entire request: the next turn SHALL NOT start
until the `Task` returned by the previous request's grain method has completed. Requests targeting different
activations SHALL NOT be serialized against each other. A turn that faults SHALL NOT prevent
subsequent turns from executing.

#### Scenario: Two slow calls to one activation never overlap

- **WHEN** two clients concurrently call a slow method on the same non-reentrant grain id
- **THEN** the second call's method body does not begin executing until the first call's
  returned `Task` has completed, and both calls succeed

#### Scenario: Calls to different activations run concurrently

- **WHEN** two slow calls are issued concurrently to two different grain ids
- **THEN** their method bodies overlap in time (neither waits for the other's turn)

#### Scenario: A faulted turn does not poison the queue

- **WHEN** a request to an activation throws, and a second request to the same activation is
  already queued
- **THEN** the second request still executes and returns its result

### Requirement: Reentrancy attributes SHALL opt an activation or method out of serial execution

Grain classes marked `[Orleans.Concurrency.Reentrant]` SHALL have all their requests execute
without the per-activation gate. Interface methods marked `[Orleans.Concurrency.AlwaysInterleave]`
SHALL execute without the gate even on non-reentrant grains. Opted-out requests MAY execute
concurrently on genuinely parallel threads — unlike Orleans, the RPC server provides no
single-threaded interleaving guarantee for them, and this divergence SHALL be documented.
Opted-out requests SHALL still count as in-flight work for deactivation and eviction purposes.

#### Scenario: Reentrant grain executes calls concurrently

- **WHEN** two clients concurrently call a slow method on the same `[Reentrant]` grain id
- **THEN** the two method bodies overlap in time

#### Scenario: AlwaysInterleave method bypasses the gate on a non-reentrant grain

- **WHEN** a long-running serial call is executing on a non-reentrant activation and a client
  calls an `[AlwaysInterleave]` method on the same activation
- **THEN** the `[AlwaysInterleave]` method executes without waiting for the serial turn to finish

### Requirement: Grain lifecycle hooks SHALL be invoked

For grain instances implementing `IGrainBase`, the server SHALL invoke `OnActivateAsync` exactly
once per activation and complete it before the activation's first request turn executes. The
server SHALL invoke `OnDeactivateAsync` exactly once per activation — on idle eviction, on
explicit deactivation (`IGrainContext.Deactivate`, e.g. via `DeactivateOnIdle()`), and on server
shutdown — after all in-flight turns for that activation have completed. If `OnActivateAsync`
throws, the activation SHALL NOT be retained: pending requests for it fail with the activation
error, and a subsequent request attempts a fresh activation.

#### Scenario: OnActivateAsync completes before the first call

- **WHEN** the first request for a grain id arrives and the grain's `OnActivateAsync` records
  its completion
- **THEN** the grain method observes that `OnActivateAsync` has already completed, and
  `OnActivateAsync` ran exactly once even if multiple first requests raced

#### Scenario: OnDeactivateAsync runs on shutdown

- **WHEN** the RPC server host stops while activations exist
- **THEN** each activation's `OnDeactivateAsync` is invoked before shutdown completes

#### Scenario: Failed activation is not cached

- **WHEN** a grain's `OnActivateAsync` throws for the first request
- **THEN** that request fails with the activation error, and a later request to the same grain
  id runs `OnActivateAsync` again on a fresh instance

### Requirement: Idle activations SHALL be collected after a configurable timeout

The server SHALL periodically deactivate and remove activations that have had no in-flight or
queued work for at least `RpcServerOptions.ActivationCollectionAge` (default 15 minutes,
mirroring Orleans `GrainCollectionOptions.CollectionAge`), scanning every
`RpcServerOptions.ActivationCollectionQuantum` (default 1 minute). Setting
`ActivationCollectionAge` to `TimeSpan.Zero` or `Timeout.InfiniteTimeSpan` SHALL disable
collection. Activations with in-flight or queued turns SHALL NOT be collected, and each executed
turn SHALL reset the activation's idle clock. Collected activations SHALL run
`OnDeactivateAsync`, and a subsequent request to the same grain id SHALL create a fresh
activation (new instance state, `OnActivateAsync` again).

#### Scenario: Idle activation is evicted

- **WHEN** an activation receives no requests for longer than the configured
  `ActivationCollectionAge`
- **THEN** its `OnDeactivateAsync` is invoked, and the next request to that grain id observes
  fresh grain state with `OnActivateAsync` invoked again

#### Scenario: Activation under load is not evicted

- **WHEN** an activation keeps receiving requests at intervals shorter than
  `ActivationCollectionAge`
- **THEN** it is not deactivated and its in-memory state persists across those requests

### Requirement: At most one live activation SHALL exist per grain id

The server SHALL maintain at most one live activation per grain id. When an activation is
deactivating, a new request for that grain id SHALL NOT create a successor activation until the
predecessor's `OnDeactivateAsync` has completed, and SHALL then be served by a fresh activation
rather than being rejected.

#### Scenario: Request during deactivation is served by the successor, without overlap

- **WHEN** a request for a grain id arrives while that grain's activation is running
  `OnDeactivateAsync`
- **THEN** the request succeeds on a new activation whose `OnActivateAsync` starts only after
  the predecessor's `OnDeactivateAsync` completed

#### Scenario: A turn outliving DeactivationTimeout delays the successor instead of overlapping it

- **WHEN** an activation begins deactivating while a turn is still running, and that turn runs
  longer than `RpcServerOptions.DeactivationTimeout`
- **THEN** `OnDeactivateAsync` still runs only after that turn completes, and the successor
  activation starts only after that — the timeout bounds the server-shutdown wait, never the
  in-flight-turn drain

#### Scenario: A hook outliving DeactivationTimeout delays the successor instead of overlapping it

- **WHEN** an activation's `OnDeactivateAsync` runs longer than
  `RpcServerOptions.DeactivationTimeout` (its `CancellationToken` is signalled at the timeout,
  but the hook does not observe it)
- **THEN** the activation is not considered deactivated until the hook actually completes, and
  the successor activation's `OnActivateAsync` starts only after that — the hook is signalled,
  never abandoned
