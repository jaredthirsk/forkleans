# Tasks — rework-async-enumerable-streaming

## 1. Server-side pull enumeration

- [x] 1.1 Add `RpcServerOptions.AsyncEnumerableMoveNextTime` (default 10 s) and
  `AsyncEnumerableExpirationTime` (default 2 min)
- [x] 1.2 Implement `RpcAsyncEnumerableGrainExtension` (public
  `IAsyncEnumerableGrainExtension` impl: batching MoveNext core, heartbeat long-poll bound,
  orphan expiry sweep, `DisposeAsync(requestId)` teardown, full teardown on activation
  disposal)
- [x] 1.3 Surface the extension from `SimpleRpcGrainContext.GetComponent<T>()` (lazy,
  per-activation, thread-safe) and dispose it during deactivation after the turn drain,
  before `OnDeactivateAsync`
- [x] 1.4 Authorize `StartEnumeration` against the inner `IAsyncEnumerableRequest`'s method in
  `RpcConnection.AuthorizeRequestAsync`

## 2. Delete the legacy push path

- [x] 2.1 Remove `RpcAsyncEnumerableRequest`/`RpcAsyncEnumerableItem`/`RpcAsyncEnumerableCancel`
  from `RpcMessage.cs` and their cases from `RpcMessageSerializer` (bytes 6–8 reserved)
- [x] 2.2 Remove server handlers: `RpcServer.HandleAsyncEnumerableRequest/Cancel` cases;
  `RpcConnection.ProcessAsyncEnumerableRequestAsync`, `CancelAsyncEnumerableAsync`,
  `StreamAsyncEnumerableMethodAsync`, `SendAsyncEnumerableItemAsync`, `SerializeResult`
  (last `0x00` framing), `_activeAsyncEnumerables`
- [x] 2.3 Remove `RpcInterfaceMethodMap` (+ ctor param and DI registration)
- [x] 2.4 Remove client dead code: `RpcGrainReference.InvokeAsyncEnumerableMethodAsync` (+ now
  unused ctor deps), `RpcAsyncEnumerableManager`, `OutsideRpcClient` stream-manager field /
  `RpcAsyncEnumerableItem` receive case / `SendRequestAsync(RpcMessage)` overload /
  `AsyncEnumerableManager` accessor
- [x] 2.5 Remove `RpcMethodAttribute.SupportsAsyncEnumerable` and the unused
  `AsyncEnumerableActivity` telemetry constants

## 3. Tests (test/Rpc)

- [x] 3.1 `IStreamingTestGrain` + `StreamingTestGrain` (counted stream, empty, faulting,
  infinite-with-delay, cancellation-observing with server-side flags, deactivation probe)
- [x] 3.2 `StreamingTests`: N items in order; empty; typed fault after k items; concurrent
  streams from one client; batching (many sync items, `WithBatchSize`); slow producer >
  MoveNext wait (heartbeat path); consumer cancel mid-stream with server-side
  finally/token-fired verification; `DeactivateOnIdle` mid-stream →
  `EnumerationAbortedException`
- [x] 3.3 Server-kill mid-stream test (reconnection-style harness): consumer faults promptly
  with `RpcConnectionLostException`
- [x] 3.4 Authorization: `[Authorize]`-gated stream method denied end-to-end (no enumerator
  created server-side)
- [x] 3.5 Full `test/Rpc` suite green (both gates as applicable)

## 4. Docs and bookkeeping

- [x] 4.1 New `src/Rpc/docs/ASYNC-ENUMERABLE-STREAMING.md`
- [x] 4.2 Remove the "unreachable" caveat from `CONNECTION-RESILIENCE.md`; drop the stale
  follow-up bullet from `INVOKABLE-DISPATCH.md`; add the streams row/notes to
  `ACTIVATION-SEMANTICS.md`
- [x] 4.3 ROADMAP: mark 1.8 done with outcome; update P.1's cancel-message phrasing (D-3)
- [x] 4.4 `openspec validate rework-async-enumerable-streaming --strict` passes
