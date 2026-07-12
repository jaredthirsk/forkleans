# Design — rework-async-enumerable-streaming

## Context

ROADMAP 1.8. The fork-era streaming path was push-based: a custom
`RpcAsyncEnumerableRequest` carried an *alphabetical method ordinal*, the server reflected over
interface methods, invoked via `MethodInfo.Invoke`, and pushed `RpcAsyncEnumerableItem`
messages framed with a `0x00` marker byte. WP1.1 replaced ordinal dispatch with serialized
Orleans invokables for unary calls; the streaming path was left behind, unreachable (no proxy
ever called the client entry point), and documented as such.

Constraints inherited from the fork exit (WP2.1b) and WP2.1b validation-2 G4:

- Public Orleans APIs only; no new internal-API dependencies. The internal
  `AsyncEnumerable<T>` / `InterfaceToImplementationMappingCache` remnants this path used must
  go, not grow.
- `GrainCancellationToken` is explicitly unsupported over RPC (NotSupportedException codec on
  both hosts). Do not reintroduce it. The stream-cancel mechanism must not conflict with the
  planned P.1 plain-`CancellationToken` unary cancellation.

## Goals / Non-Goals

- Goals: `IAsyncEnumerable<T>` grain methods work end-to-end over RPC from generated proxies
  with zero app-visible ceremony; ordinal dispatch and `0x00` framing deleted; end-to-end
  cancellation with server-side enumerator teardown; defined backpressure; defined
  reconnect/eviction semantics; the test suite covers all of it.
- Non-Goals: Orleans pub/sub streams; unary call cancellation (P.1); observer support (1.9);
  unreliable-delivery streaming (see D-9); resuming streams across reconnects.

## Decisions

### D-1. Pull-based enumeration over the existing unary path (not a fixed-up push protocol)

The client side of Orleans' `IAsyncEnumerable` support is entirely public and entirely
client-local: the generated proxy method for `IAsyncEnumerable<T> Foo(...)` does
`return request.InitializeRequest(this);` — it returns the generated
`AsyncEnumerableRequest<T>` invokable itself as the `IAsyncEnumerable<T>`. Enumerating it
drives `AsyncEnumeratorProxy<T>`, which calls
`TargetGrain.AsReference<IAsyncEnumerableGrainExtension>()` and then issues ordinary unary
grain calls: `StartEnumeration<T>(requestId, request)`, `MoveNext<T>(requestId)`,
`DisposeAsync(requestId)`. Over RPC those calls flow through the existing WP1.1 invokable
dispatch (`RpcGrainReferenceRuntime` → `OutsideRpcClient.InvokeAsync` → serialized invokable →
`RpcCatalog.InvokeAsync`), so:

- **Method identity is carried by the serialized invokable** — the `AsyncEnumerableRequest<T>`
  argument inside `StartEnumeration`'s invokable *is* the generated invokable for the target
  method (overload-safe, rename-safe, covered by the handshake contract hash). No ordinal
  anywhere.
- **The client needs no new code.** Verified prerequisites: `Proxy_IAsyncEnumerableGrainExtension`
  and its invokables ship in stock `Orleans.Core.Abstractions` 9.1.2 and reach
  `TypeManifestOptions.InterfaceProxies` via `AddSerializer`'s referenced-assembly scan, so
  `RpcProxyProvider`/`RpcGrainReferenceActivatorProvider` bind them to the RPC runtime like any
  other proxy; `Cast`/`AsReference` already routes through the keyed-"rpc" activator; extension
  polls carry the same `GrainId`, so zone-detection routing sends them to the same server as
  the grain's unary calls.
- **Resilience needs no stream registry.** Every poll is a normal pending request: an in-flight
  poll fails fast on loss via `FailPendingRequestsForServer`; the next poll fails fast via the
  connection-state check. The push path's parallel machinery
  (`RpcAsyncEnumerableManager.AssociateServer`/`FailOperationsForServer`, WP1.3 validation-1 L4's
  "non-arbitrary connection choice for `RpcAsyncEnumerableCancel`", and the
  `CreateStream`-after-`Task.Run` registration race) is deleted, not fixed — the races cannot
  exist when there is no separate channel.

Alternative considered — fix the push protocol (replace `MethodId` with a serialized
invokable, wire the client entry point): rejected. Stock codegen never calls a pluggable
client entry point for `IAsyncEnumerable` methods (the proxy returns the request object
directly), so wiring the push path would require forking proxy generation — reintroducing
fork surface that WP2.1b just eliminated. Push also needs its own correlation, cancellation
message, flow control, and loss handling; pull inherits all four from the unary path.

Trade-off accepted: pull adds one round-trip per batch (latency ≥ RTT between batches) versus
push's fire-and-forget. For a UDP game library that is acceptable for the feature's use cases
(finite result streams, progress feeds); high-frequency fan-out remains the domain of 1.9
observers. `MaxBatchSize` (default 100, `WithBatchSize(n)`) amortizes the round trips;
synchronously-available items are batched into a single response.

### D-2. Server: own `IAsyncEnumerableGrainExtension` implementation, public APIs only

Orleans' `AsyncEnumerableGrainExtension` is internal and depends on internal plumbing
(`ITimerRegistry` component, `CoarseStopwatch`, single-threaded activation assumptions). The
RPC server gets its own `RpcAsyncEnumerableGrainExtension`:

- One instance per activation, created lazily by `SimpleRpcGrainContext.GetComponent<T>()`
  when `T == IAsyncEnumerableGrainExtension` (the generated extension invokable's `SetTarget`
  calls `holder.GetComponent<IAsyncEnumerableGrainExtension>()`; grain-implemented components
  still win, matching the existing `GrainInstance is TComponent` fast path).
- `StartEnumeration<T>`: `request.SetTarget(grainContext)` (binds the target grain instance
  via the context's `GetTarget`), `request.InvokeImplementation()` to obtain the
  `IAsyncEnumerable<T>`, `GetAsyncEnumerator(cts.Token)` with a per-enumeration CTS, then the
  shared MoveNext core.
- MoveNext core mirrors Orleans' batching contract: drain synchronously-completing
  `MoveNextAsync()` results up to `MaxBatchSize` into `Element`/`Batch`; on the first
  asynchronous completion, park the pending `Task<bool>` and return what was collected; with
  nothing collected, await the pending task up to `RpcServerOptions.AsyncEnumerableMoveNextTime`
  (default 10 s — safely under the 30 s default request timeout) and return `Heartbeat` on
  expiry (the client's `AsyncEnumeratorProxy` re-polls on `Heartbeat` transparently).
- Enumerator faults: remove + dispose, rethrow — the generated invokable converts it to an
  `ExceptionResponse`, so the consumer observes the grain's original exception type from
  `await foreach`, exactly like a unary call.
- Unknown `requestId` → `EnumerationResult.MissingEnumeratorError` → the client proxy throws
  `EnumerationAbortedException` ("the remote grain was deactivated…"), Orleans' own semantic.
- Unlike Orleans' single-threaded activations, RPC extension methods run genuinely
  concurrently (see D-6), so the enumerator table is lock-guarded and expiry runs on a plain
  `System.Threading.Timer`, not a grain timer.

### D-3. Cancellation: unary `DisposeAsync`, no control message — and the P.1 interplay

Consumer-side stop (dispose of the enumerator, `break` from `await foreach`, or a
`WithCancellation` token observed between polls) already ends with the client proxy calling
`DisposeAsync(requestId)` — a plain unary call. The server cancels the enumeration's CTS
(observed by producers that take `[EnumeratorCancellation]` tokens), awaits any parked
`MoveNextAsync`, and disposes the enumerator — running the producer's `finally` blocks. No
enumerator leaks; verified by test.

Consequence for the prompt's `RpcAsyncEnumerableCancel` shape requirement: that message
existed only for the push protocol and is **deleted**, because in the pull model there is no
long-lived in-flight request to cancel out-of-band — the longest anything is in flight is one
bounded long-poll, and teardown is an ordinary correlated request of its own. This does not
constrain ROADMAP P.1: unary cancellation still needs a cancel message correlated to the
in-flight request's `MessageId`, and it can be designed fresh (nothing in the wire protocol
now claims that role; type bytes 6–8 stay reserved, so P.1 can take byte 9). The ROADMAP P.1
entry's "same shape as 1.8's `RpcAsyncEnumerableCancel`" phrasing is updated to reflect this.
`GrainCancellationToken` remains unsupported; this change neither uses nor bridges it. A
`CancellationToken` *parameter* on a streaming grain method remains unsupported over RPC
(P.1); server-side producers observe cancellation via `[EnumeratorCancellation]` on the
implementation's parameter-less token or the token passed to `GetAsyncEnumerator` — i.e. the
token our extension supplies.

Cancellation latency: the token is checked between polls, so a consumer cancel during an
in-flight long-poll takes effect after that poll returns (bounded by
`AsyncEnumerableMoveNextTime`). Matching Orleans behavior; documented.

### D-4. Backpressure: real, pull-based

The server produces only what the client has pulled: at most one batch beyond the consumer's
current position, never ahead of an outstanding poll. There is no unbounded buffering anywhere
(the push design buffered unboundedly in the client channel). This is strictly stronger than
"documented lack of backpressure" — it is inherent flow control, documented as such.

### D-5. Orphaned enumerators: expiration

If a client vanishes without `DisposeAsync` (crash, connection loss), no poll will ever come.
Enumerators whose last poll is older than `RpcServerOptions.AsyncEnumerableExpirationTime`
(default 2 minutes; also the cap on how long a *deliberately* slow consumer may pause between
pulls) and that have no productive pending `MoveNextAsync` are cancelled and disposed by a
periodic sweep (`expiration / 4` period). Orleans has the same semantic (10 s intended;
its `FromSeconds`/milliseconds mixup makes it ~2.8 h in practice — we choose our own value
deliberately). The expiry also releases the activation to normal idle collection.

### D-6. Activation-semantics interplay (WP1.5)

- `IAsyncEnumerableGrainExtension`'s methods are `[AlwaysInterleave]` (on the Orleans
  interface), so polls bypass the serial turn queue — a long-poll MUST NOT hold the turn gate
  for up to 10 s. Consequence (existing documented divergence for interleaved calls): the
  producer's enumerator body runs *genuinely concurrently* with the grain's serial turns.
  Stream items do NOT respect serial turns; grains that mutate shared state from a streaming
  producer must guard it. Documented in `ACTIVATION-SEMANTICS.md`.
- **An actively-polled stream counts as activity for idle eviction**: every poll is a turn —
  it bumps `_inFlightTurns` (in-flight long-poll blocks collection outright) and refreshes
  `_lastActivityTimestamp`. A stream nobody polls does *not* keep the activation alive; after
  `AsyncEnumerableExpirationTime` its enumerator is swept and the activation idles out normally.
- Deactivation (idle collection, `DeactivateOnIdle`, shutdown) disposes the extension after
  the turn drain and before `OnDeactivateAsync` — producers stop before the grain's teardown
  hook runs. Same never-abandon discipline as turns/hooks (bounded-wait warning, then keep
  waiting). A subsequent poll reaches a fresh activation, finds no enumerator, and the
  consumer gets `EnumerationAbortedException` — streams do not silently restart.

### D-7. Reconnect story

A stream is a sequence of unary polls, so the `rpc-client-resilience` contract applies
verbatim: loss during an in-flight poll → prompt `RpcConnectionLostException` from
`await foreach`; next poll while `Reconnecting` → same, fail-fast; poll issued after a
successful reconnect → server-side state is gone → `EnumerationAbortedException`. Streams are
never auto-resumed (consistent with "connection-lost failures are never retried"); the
consumer restarts the enumeration, obtaining a fresh `IAsyncEnumerable<T>` from the same
proxy. The spec regains an explicit requirement for this (ADDED delta), replacing the
"unreachable code" caveat.

### D-8. Authorization must target the streamed method

`RpcConnection.AuthorizeRequestAsync` authorizes `invokable.GetMethod()` — for a stream start
that is `IAsyncEnumerableGrainExtension.StartEnumeration`, which carries no app attributes, so
`[Authorize]`/`[RequireRole]` on the `IAsyncEnumerable<T>` method would be silently bypassed.
Fix: when the invokable is a `StartEnumeration` call, unwrap its `IAsyncEnumerableRequest`
argument (itself an `IInvokable`) and authorize against *its* method/interface.
`MoveNext`/`DisposeAsync` carry only the `requestId` and are authorized implicitly by the
start (an id is unguessable — a 128-bit GUID minted by the caller — and scoped to the
connection's grain).

### D-9. Delivery mode: streams are always reliable-ordered

The pull protocol rides request/response pairs; responses to unattributed extension methods
resolve to `ReliableOrdered` (the default). `[RpcMethod(DeliveryMode = Unreliable)]` on an
`IAsyncEnumerable<T>` method has no effect — the attribute never reaches the wire because the
target method's invokable is invoked in-process by the extension. Documented; unreliable
high-frequency push is 1.9-observer territory. The dead `RpcMethodAttribute.SupportsAsyncEnumerable`
flag is deleted with the rest of the scaffolding.

### D-10. Implementation discovery: `VoidTaskResultCodec` had to go

First end-to-end run returned `null` for every enumeration batch. Root cause: the fork-era
`VoidTaskResultCodec`, registered as a DI `IFieldCodec<object>` on both hosts, hijacked the
codec for all `object`-typed fields (its `CanHandle` filter is never consulted on that
resolution path) — writing a null reference on serialize and skipping the field on
deserialize. It predates WP1.1: the old `SerializeResult` path could leak
`System.Threading.Tasks.VoidTaskResult` into result serialization; with invokable dispatch,
void results are `Response.Completed` and the leak is impossible. Deleted (file plus both
registrations); no other test relied on `object`-typed payloads, which is why the bug stayed
invisible until streams exercised them.

## Risks / Trade-offs

- **Per-batch round trip** (D-1) → acceptable for the feature's scope; mitigated by batching;
  observers (1.9) cover push workloads.
- **Concurrent producer vs. serial turns** (D-6) → real divergence from Orleans'
  single-threaded interleaving; already the documented RPC-wide semantic for
  `[AlwaysInterleave]`; called out specifically for streams.
- **Expiration kills very slow consumers** (D-5) → configurable; default 2 min is generous
  against the 10 s poll cadence (heartbeats keep the cadence up even when no items flow).
- **Public-type deletions** (proposal) → all deleted types were dead code unreachable from any
  proxy; no consumer can have working code on them.

## Migration Plan

No app-code migration: the feature goes from "does not work" to "works". Consumers that
referenced the deleted protocol classes (only plausible via reflection/experiments) remove
those references. Wire: no version bump; bytes 6–8 reserved.

## Open Questions

None blocking. P.1 will design the unary cancel message independently (D-3).
