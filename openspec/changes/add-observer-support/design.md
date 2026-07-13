## Context

RPC observers currently use a one-way `RpcObserverRequest`. Orleans-generated invokables already
return a serializable `Response`, and ordinary RPC requests already correlate that response through
`RpcMessage.MessageId` and `RpcResponse.RequestId`. The reverse path needs those same semantics
without adding a second response type or changing unkeyed Orleans services.

## Goals / Non-Goals

- Goals: full Orleans return-type parity, `[OneWay]` parity, correlated result/exception delivery,
  bounded failure of a gone client, and preservation of the existing authorization, route binding,
  bounded queue, and weak-target protections.
- Non-goals: a reverse connection, retries of an awaited observer callback, cancellation of user
  callback code, or changes to upstream Orleans source.

## Decisions

### D1. Use `RpcResponse` and the observer request id in both directions

`RpcObserverRequest` gains a `ResponseExpected` bit in protocol v4. For a non-`void`, non-
`[OneWay]` method, the server registers a pending completion under that request's `MessageId` and
the client returns the existing `RpcResponse` with its `RequestId` set to that id. Its payload is
the normal isolated-session serialization of Orleans' `Response`, so a returned value and an
exception use exactly the normal RPC response representation. `void` and `[OneWay]` callbacks do
not create a pending completion.

### D2. Preserve Orleans' return/one-way rules

The directory accepts exactly `void`, `Task`, `Task<T>`, `ValueTask`, and `ValueTask<T>`.
`IRequest.Options` determines `[OneWay]`; it is independent of the CLR return type. The server
runtime's `InvokeMethodAsync` paths await two-way callbacks, while its synchronous `InvokeMethod`
path sends `void` callbacks one-way. A `[OneWay] Task` or `ValueTask` invocation completes after
send initiation and observes/logs later send failures.

### D3. Bound every awaited callback

The server uses an invokable's existing default response timeout when supplied; otherwise
`RpcServerOptions.ObserverResponseTimeoutMs` provides a positive 30-second fallback. Connection
loss completes all pending observer responses with `RpcConnectionLostException`; queue rejection
and stopped/unknown targets return a failed `RpcResponse`; timeout removes the completion and
throws a descriptive `TimeoutException`. A grain turn which awaits an observer naturally stays
occupied, matching Orleans. `[Reentrant]` does not make a wait disappear; applications can use it
for interleaving or opt out of awaiting with `[OneWay]`.

### D4. Keep receive validation and queue ownership intact

The client independently derives whether a response is legal from the exact generated invokable,
its allowed observer method, and `IRequest.Options`; a mismatch with `ResponseExpected` is
rejected before application invocation. Queue entries own the invokable as before. For a two-way
item, the queue serializes its `Response` (including exception responses) only after application
execution and emits the correlated response. Stopped queued items fail their pending caller without
waiting for user code; a dequeued item may still finish after delete/stop returns.

## Risks / Trade-offs

- Awaiting a slow client holds the calling grain turn until a response, connection failure, or
  timeout. This is the intentional Orleans-compatible behavior and is documented prominently.
- A callback response sent after a timeout or disconnect is harmlessly ignored as an unknown
  correlation id.
- Protocol v4 refuses v3 peers at handshake, preventing a two-way proxy from silently talking to
  a peer that cannot respond.

## Migration Plan

Deploy compatible v4 client and server packages together. Existing `void` observer code retains
its one-way behavior. Applications that want a result remove `[OneWay]` and await the observer
method; applications that want fire-and-forget task methods add `[OneWay]`.
