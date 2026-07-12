# rpc-async-enumerable Specification

## Purpose
Define pull-based `IAsyncEnumerable<T>` streaming over Granville RPC, including dispatch,
batching, teardown, activation-lifecycle safety, and streamed-method authorization.

## Requirements
### Requirement: Streaming Grain Methods Dispatch by Invokable Identity

Grain interface methods returning `IAsyncEnumerable<T>` SHALL work end-to-end over Granville
RPC from code-generated proxies, using Orleans' pull-based enumeration: the generated
`AsyncEnumerableRequest<T>` invokable — carrying the method identity (including overload
resolution) and typed arguments — travels inside ordinary unary
`IAsyncEnumerableGrainExtension` calls (`StartEnumeration`/`MoveNext`/`DisposeAsync`) over the
existing invokable dispatch path. Method resolution SHALL NOT use positional/ordinal method
identifiers or reflection-based method lookup. Items SHALL be delivered to the consumer in
production order, and a fault thrown by the server-side enumeration SHALL surface to the
consumer's `await foreach` with the original exception type (subject to the same
type-availability rules as unary calls).

#### Scenario: Grain method streams N items to a client

- **WHEN** a client enumerates an `IAsyncEnumerable<T>` grain method that yields N items and
  completes
- **THEN** the consumer receives exactly those N items in order and the enumeration completes
  normally

#### Scenario: Empty stream completes

- **WHEN** the grain method's enumerable completes without yielding
- **THEN** the consumer's `await foreach` completes normally with zero iterations

#### Scenario: Producer exception faults the consumer with the original type

- **WHEN** the server-side enumerator throws a typed exception after yielding some items
- **THEN** the consumer receives the yielded items and then the same exception type from
  `await foreach`, and the server-side enumerator is disposed

#### Scenario: Concurrent streams from one client are independent

- **WHEN** a client concurrently enumerates multiple streams (same or different grains)
- **THEN** each enumeration receives its own items in order, unaffected by the others

### Requirement: Pull-Based Flow Control and Batching

Stream production SHALL be pull-based: the server produces items only in response to client
polls and SHALL NOT buffer unboundedly ahead of the consumer — at most one batch is collected
per poll. Items that are available synchronously SHALL be batched into a single response, up
to the request's `MaxBatchSize` (default 100, settable per-enumeration via `WithBatchSize`).
When no item becomes available within `RpcServerOptions.AsyncEnumerableMoveNextTime`
(default 10 s), the server SHALL return a heartbeat instead of holding the poll open past the
client's request timeout, and the client SHALL transparently re-poll. Stream traffic SHALL use
reliable-ordered delivery regardless of any `[RpcMethod]` delivery mode on the streamed
method.

#### Scenario: Synchronously available items arrive as one batch

- **WHEN** the producer yields many items without awaiting and the consumer polls
- **THEN** a single poll returns up to `MaxBatchSize` items and the producer is not advanced
  past the batch that was returned

#### Scenario: Slow producer sustains the stream via heartbeats

- **WHEN** the producer takes longer than `AsyncEnumerableMoveNextTime` (but less than the
  orphan expiration) to yield the next item
- **THEN** the consumer receives the item without any request timing out

### Requirement: Consumer-Initiated Cancellation Tears Down Server-Side Enumeration

Disposing the consumer-side enumerator SHALL tear down the server-side enumeration — this
includes `break`/early exit from `await foreach` and cancellation via `WithCancellation`,
all of which result in a teardown call to the server, which
SHALL cancel the enumeration's cancellation token, dispose the server-side enumerator (running
its `finally` blocks), and release all per-enumeration state. No enumerator SHALL be leaked.
Cancellation via `WithCancellation` is observed between polls: an in-flight poll completes
first, so teardown latency is bounded by `AsyncEnumerableMoveNextTime`. This mechanism SHALL
NOT use `GrainCancellationToken`, which remains unsupported over RPC.

#### Scenario: Consumer cancels mid-stream

- **WHEN** a consumer stops enumerating (dispose or `WithCancellation` cancel) after receiving
  some items of a longer stream
- **THEN** the server-side enumerator's cancellation token fires and its `finally` block runs,
  observable on the server, within a bounded time

### Requirement: Orphaned Enumerators Expire

The server SHALL cancel and dispose, via a periodic sweep, any enumerator that has not been
polled for `RpcServerOptions.AsyncEnumerableExpirationTime` (default 2 minutes), so a client that vanishes without teardown (crash, connection
loss) cannot leak enumerators or pin the activation indefinitely. A poll arriving after
expiration SHALL fault the consumer with `EnumerationAbortedException`.

#### Scenario: Client stops polling without disposing

- **WHEN** a client begins enumerating and then never polls again nor calls teardown
- **THEN** after the expiration window the server disposes the enumerator and the grain's
  activation becomes eligible for normal idle collection

### Requirement: Streams Interact Safely with Activation Semantics

Enumeration polls SHALL execute as `[AlwaysInterleave]` turns: they bypass the serial turn
queue (a long-poll never blocks the grain's other turns), which means the streaming producer's
code runs genuinely concurrently with the grain's serial turns — stream items do NOT respect
serial turn ordering, per the documented RPC interleaving divergence. An actively polled
stream SHALL count as activity for idle-eviction purposes (polls refresh the activation's
last-activity time; an in-flight poll blocks collection). Deactivation of the activation
(idle collection, `DeactivateOnIdle`, shutdown) SHALL dispose all of its enumerators after
in-flight turns drain and before `OnDeactivateAsync` runs; a poll for an enumeration that
belonged to a previous activation SHALL fault the consumer with
`EnumerationAbortedException` rather than silently restarting the stream.

#### Scenario: Stream survives while actively polled

- **WHEN** a consumer keeps polling a stream at intervals shorter than the idle-collection age
- **THEN** the activation is not collected while the stream is being consumed

#### Scenario: Deactivation mid-stream aborts the enumeration

- **WHEN** the grain's activation deactivates while a consumer holds an active enumeration
- **THEN** the server disposes the enumerator during deactivation and the consumer's next poll
  faults with `EnumerationAbortedException`

### Requirement: Stream Start Is Authorized Against the Streamed Method

Authorization for starting an enumeration SHALL be evaluated against the underlying
`IAsyncEnumerable<T>` grain method's authorization attributes (interface and method), not
against the `IAsyncEnumerableGrainExtension` indirection, so the extension path cannot be used
to bypass `[Authorize]`/`[RequireRole]` on the streamed method. Subsequent polls and teardown
for an established enumeration are correlated by the caller-supplied 128-bit request id and
require no separate authorization.

#### Scenario: Unauthorized stream start is denied

- **WHEN** the streamed method requires authorization the connection's identity does not
  satisfy and a client attempts to enumerate it
- **THEN** the enumeration faults with the authorization denial and no server-side enumerator
  is created
