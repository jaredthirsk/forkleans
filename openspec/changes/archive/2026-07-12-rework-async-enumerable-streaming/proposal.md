# Change: Rework `IAsyncEnumerable<T>` streaming to Orleans' pull-based enumeration (ROADMAP 1.8)

## Why

`IAsyncEnumerable<T>` grain methods do not work over Granville RPC today — the path is dead
code. The client entry point (`RpcGrainReference.InvokeAsyncEnumerableMethodAsync`) has no
callers, the server half (`RpcConnection.StreamAsyncEnumerableMethodAsync`) still resolves the
target method by the legacy alphabetical method ordinal that WP1.1 eliminated for regular calls,
and `RpcConnection.SerializeResult`'s legacy `0x00` marker-byte framing survives only for this
path. Streaming is a wanted first-class feature (decision 2026-07-09: keep and finish).

## What Changes

- **Adopt Orleans' native pull-based enumeration instead of reviving the push protocol.**
  Stock Orleans 9.1.2 already ships everything the client needs as public API: the generated
  proxy for an `IAsyncEnumerable<T>`-returning method returns a serializable
  `AsyncEnumerableRequest<T>` invokable (method identity + typed arguments — exactly the
  post-WP1.1 "method identity carried by the serialized invokable" mechanism), and enumeration
  drives unary `IAsyncEnumerableGrainExtension.StartEnumeration/MoveNext/DisposeAsync` calls
  through the existing WP1.1 invokable dispatch path. No new wire messages, no new client code.
- **Server:** implement `IAsyncEnumerableGrainExtension` on public APIs only
  (`RpcAsyncEnumerableGrainExtension`, a per-activation component surfaced via
  `SimpleRpcGrainContext.GetComponent`), with batching, bounded long-poll heartbeats, orphaned
  enumerator expiration, and enumerator teardown on deactivation. New `RpcServerOptions`:
  `AsyncEnumerableMoveNextTime` (long-poll bound) and `AsyncEnumerableExpirationTime`
  (orphan expiry).
- **Authorization:** `StartEnumeration` authorizes against the *underlying grain method's*
  attributes (unwrapping the inner `IAsyncEnumerableRequest`), so `[Authorize]`/`[RequireRole]`
  on an `IAsyncEnumerable<T>` method cannot be bypassed by the extension indirection.
- **Delete the legacy push path** — **BREAKING** (public types removed from
  `Granville.Rpc.Abstractions`/`Granville.Rpc.Sdk`, all dead code):
  `RpcAsyncEnumerableRequest`/`RpcAsyncEnumerableItem`/`RpcAsyncEnumerableCancel` protocol
  messages (wire message type bytes 6–8 retired and reserved),
  `RpcGrainReference.InvokeAsyncEnumerableMethodAsync`, `RpcAsyncEnumerableManager`,
  `OutsideRpcClient.SendRequestAsync(RpcMessage)`, the server's
  `ProcessAsyncEnumerableRequestAsync`/`CancelAsyncEnumerableAsync`/
  `StreamAsyncEnumerableMethodAsync`/`SerializeResult` (the last `0x00` framing),
  `RpcInterfaceMethodMap` (the last remnant of Orleans'
  `InterfaceToImplementationMappingCache`), and `RpcMethodAttribute.SupportsAsyncEnumerable`.
- **Delete `VoidTaskResultCodec`** (found during implementation): the fork-era "safety net"
  for the old `SerializeResult` path was registered as an `IFieldCodec<object>` on both
  hosts, which made it the codec for *every* polymorphic `object`-typed field — its
  `WriteField` emits a null reference and its `ReadValue` skips the field, so any
  `object`-typed payload silently round-tripped as `null` (it broke the enumeration
  protocol's `(EnumerationResult, object)` responses, and would have corrupted any future
  `object`-typed surface). The leak it guarded against is impossible post-WP1.1: void results
  travel as `Response.Completed`, never as a serialized `VoidTaskResult`.
- **Cancellation:** consumer dispose / `WithCancellation` issues a unary
  `DisposeAsync(requestId)` extension call; the server cancels the enumeration token and
  disposes the enumerator. There is no longer a stream-cancel *control message* — see
  design.md D-3 for the ROADMAP P.1 interplay (`GrainCancellationToken` stays unsupported;
  nothing here reintroduces it).
- **Resilience:** streams fault promptly on connection loss via their underlying unary polls —
  restores the async-enumerable fault-on-loss requirement to `rpc-client-resilience`
  (struck as unreachable in the WP1.3 fix pass; the separate stream-registry plumbing
  (`AssociateServer`/`FailOperationsForServer`) is deleted along with the push path because
  polls are ordinary pending requests that already fail fast).
- **Docs:** new `src/Rpc/docs/ASYNC-ENUMERABLE-STREAMING.md`; remove the "unreachable"
  caveats from `CONNECTION-RESILIENCE.md` and `INVOKABLE-DISPATCH.md`; document the
  activation-semantics interplay in `ACTIVATION-SEMANTICS.md`.

## Impact

- Affected specs: `rpc-async-enumerable` (new capability), `rpc-client-resilience` (ADDED
  requirement: streams fault on connection loss).
- Affected code: `src/Rpc/Orleans.Rpc.Server` (new extension, context/component wiring,
  deletions), `src/Rpc/Orleans.Rpc.Client` (deletions only), `src/Rpc/Orleans.Rpc.Abstractions`
  (protocol message deletions, options), `src/Rpc/Orleans.Rpc.Sdk` (dead attribute property),
  `test/Rpc` (new streaming grain + test suite), `src/Rpc/docs`, `granville/ROADMAP.md`.
- Wire compatibility: protocol version stays 2. Message type bytes 6–8 were only ever consumed
  by dead code; they are reserved and rejected as unknown.
- Fork-exit constraint respected: no new Orleans-internal API access — the whole design rides
  public types (`AsyncEnumerableRequest<T>`, `IAsyncEnumerableGrainExtension`,
  `EnumerationResult`, `EnumerationAbortedException`) and deletes one of the two remaining
  internal-shaped remnants (`RpcInterfaceMethodMap`).
