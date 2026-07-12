# `IAsyncEnumerable<T>` streaming over Granville RPC

Status: implemented (openspec `rework-async-enumerable-streaming`, ROADMAP 1.8).
Spec: `openspec/specs/rpc-async-enumerable/spec.md` (after archive; until then the change's
delta). Tests: `test/Rpc/Orleans.Rpc.Tests/StreamingTests.cs`.

## What works

A grain interface method returning `IAsyncEnumerable<T>` streams to RPC clients with no
ceremony:

```csharp
public interface ITelemetryGrain : IRpcGrainInterfaceWithStringKey
{
    IAsyncEnumerable<Sample> Watch(int sensorId);
}

// client
await foreach (var sample in grain.Watch(42)) { ... }
await foreach (var s in grain.Watch(42).WithBatchSize(10).WithCancellation(token)) { ... }
```

## How it works: Orleans' pull model over ordinary unary calls

There is no streaming wire protocol. Granville RPC reuses Orleans' own public pull-based
enumeration machinery end to end:

- The code-generated proxy method returns the generated `AsyncEnumerableRequest<T>` — an
  invokable carrying the method identity (overload-safe) and typed arguments — directly as
  the `IAsyncEnumerable<T>` (`[ReturnValueProxy]`; the reference runtime is not involved).
- Enumerating it drives Orleans' `AsyncEnumeratorProxy<T>`, which casts the grain reference
  to `IAsyncEnumerableGrainExtension` and issues ordinary unary calls over the standard
  invokable dispatch path: `StartEnumeration(requestId, request)` → repeated
  `MoveNext(requestId)` polls → `DisposeAsync(requestId)` teardown.
- Server-side, `RpcAsyncEnumerableGrainExtension` (a per-activation component surfaced via
  `SimpleRpcGrainContext.GetComponent`) binds the inner request to the activation
  (`SetTarget` + `InvokeImplementation` — the same invokable-carried dispatch as unary
  calls), enumerates, and answers each poll with an element, a batch, completion, or a
  heartbeat. It is a from-scratch public-API implementation (fork-exit constraint); Orleans'
  internal `AsyncEnumerableGrainExtension` is not used.

Because every stream interaction is an ordinary correlated request, streams inherit the
unary path's routing (same `GrainId` → same zone/server), delivery (always ReliableOrdered),
authorization, contract-hash validation, and connection-loss semantics.

## Semantics

| Concern | Behavior |
|---|---|
| Backpressure | Inherent (pull): the server produces at most one batch per poll, never ahead of the consumer. No unbounded buffering anywhere. |
| Batching | Synchronously-available items are batched per poll, up to `MaxBatchSize` (default 100; per-enumeration `WithBatchSize(n)`). |
| Slow producers | A poll long-waits `RpcServerOptions.AsyncEnumerableMoveNextTime` (default 10 s), then returns a heartbeat; the client re-polls transparently. Streams never trip the request timeout while the producer is merely slow. |
| Cancellation | Consumer dispose / `break` / `WithCancellation` → unary `DisposeAsync(requestId)` → server cancels the enumeration token (visible to producers via `[EnumeratorCancellation]`) and disposes the enumerator (`finally` runs). `WithCancellation` is observed between polls, so teardown latency is bounded by the poll wait. `GrainCancellationToken` remains unsupported over RPC; a `CancellationToken` grain-method *parameter* is ROADMAP P.1. |
| Orphans | Enumerators not polled for `RpcServerOptions.AsyncEnumerableExpirationTime` (default 2 min) are cancelled and disposed by a sweep — the leak guard when a client vanishes without teardown, and the cap on consumer pauses between pulls. A poll which is still actively serving its client is never expired mid-request, even if the poll/expiration options are configured in the opposite order. |
| Errors | A producer exception surfaces from `await foreach` with its original type, like unary calls. Items batched in the same poll window as a synchronous throw are discarded with it (Orleans behavior); items already delivered stay delivered. |
| Delivery mode | Always ReliableOrdered. `[RpcMethod(DeliveryMode = …)]` on an `IAsyncEnumerable` method has no effect (the method's invokable is invoked in-process by the extension). Unreliable high-frequency push is observer (1.9) territory. |
| Authorization | Stream starts are authorized against the *streamed method's* attributes (the server unwraps the inner request), so `[Authorize]`/`[RequireRole]` cannot be bypassed via the extension indirection. `MoveNext` and teardown inherit that successful decision; they are not re-filtered as framework-extension methods (which would break default-deny application whitelists). Unknown 128-bit stream ids are rejected as missing. |
| Latency | One round trip per batch. Fine for finite result streams and progress feeds; not a push channel for per-tick game state. |

## Activation semantics interplay (see ACTIVATION-SEMANTICS.md)

- Extension polls are `[AlwaysInterleave]` turns: they bypass the serial turn queue, so a
  long-poll never blocks the grain's other turns — and consequently the streaming producer's
  code runs **genuinely concurrently** with the grain's serial turns (the documented RPC
  interleaving divergence). Guard shared state touched by a streaming producer.
- An actively-polled stream counts as activity: polls refresh the idle-collection clock and
  an in-flight poll blocks collection outright. An unpolled stream does not keep the
  activation alive; after expiration the activation idles out normally.
- Activation-level deactivation wakes parked polls before the turn drain, so a long-poll does
  not consume the deactivation budget; enumerator cancellation/disposal still happens after
  in-flight turns drain and before `OnDeactivateAsync`, preserving legal iterator teardown and
  the never-abandon discipline. A later poll reaches a fresh activation and the consumer gets
  `EnumerationAbortedException` — streams never silently restart. During server shutdown,
  transport loss retains precedence and active consumers receive `RpcConnectionLostException`.

## Connection loss and reconnect (see CONNECTION-RESILIENCE.md)

- Loss during an in-flight poll → prompt `RpcConnectionLostException` from `await foreach`.
- Poll while `Reconnecting` → same, fail-fast.
- Poll after a completed reconnect → `EnumerationAbortedException` (server-side enumeration
  state does not survive the connection).
- Streams are never auto-resumed; restart the enumeration from the same proxy (typically
  from the `Connected(IsReconnection = true)` hook).

## What was deleted (fork history)

The original fork carried a push-based streaming protocol that never became reachable:
`RpcAsyncEnumerableRequest`/`Item`/`Cancel` wire messages (type bytes 6–8, now reserved),
an alphabetical-method-ordinal dispatch path on the server, `0x00` marker-byte result
framing, a client-side stream registry (`RpcAsyncEnumerableManager`), and the
`VoidTaskResultCodec` safety net (which, registered as `IFieldCodec<object>`, silently
nulled every polymorphic `object` field). All of it was removed by this rework.
