# RPC observers (`IGrainObserver`)

Granville RPC supports Orleans' standard client-observer pattern over the existing duplex RPC
connection. A client creates a typed object reference, passes it to a grain, and receives
server-pushed callbacks without polling or opening a reverse connection. Observer methods can be
one-way or awaited round trips, just as they can in Orleans.

## Define and subscribe an observer

Observer interfaces must derive from `IGrainObserver`. Methods may return `void`, `Task`,
`Task<T>`, `ValueTask`, or `ValueTask<T>`:

```csharp
public interface IGameObserver : IGrainObserver
{
    Task ChatReceived(string sender, string message);

    Task<string> GetNickname();

    [OneWay]
    Task PositionChanged(float x, float y);

    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    void AmbientEffectPlayed(string effect);
}
```

Create the local implementation and pass the returned reference—not the implementation—to the
grain:

```csharp
var implementation = new GameObserver();
var observer = client.CreateObjectReference<IGameObserver>(implementation);
await game.Subscribe(observer);
```

Each creation returns a distinct generated proxy with an Orleans-shaped address:
`sys.client/<RpcClientOptions.ClientId>+<random observer scope>`. The local implementation is held
weakly. Keep the implementation alive for as long as callbacks are wanted.

To stop an application subscription, first unsubscribe using the same reference. Then delete the
reference to remove its local addressability:

```csharp
await game.Unsubscribe(observer);
client.DeleteObjectReference<IGameObserver>(observer);
```

`DeleteObjectReference` accepts only a live reference created by that same RPC client. Passing the
raw implementation, a foreign reference, a non-observer reference, or an already-deleted reference
throws. Local deletion is immediate; a reliable-ordered deregistration is sent to connected servers
in the background. Disconnect teardown is the final cleanup guarantee.

Server-side `IGrainFactory.CreateObjectReference` and `DeleteObjectReference` remain unsupported.
RPC observer references specifically address objects owned by connected clients.

## Delivery, ordering, and overload

`void` observer methods are always one-way. `[OneWay]` is also the explicit fire-and-forget opt-in
for `Task` and `ValueTask` methods. Those calls return after the generated invokable is serialized
and the transport send is initiated; they do not wait for client execution, queue capacity,
transport acknowledgment, reconnection, or a callback result.

A non-`[OneWay]`, non-`void` observer call is a real round trip. The server correlates the
callback's existing request id with the client's normal `RpcResponse`, so values and application
exceptions flow back to the calling grain. Awaiting that callback inside a grain turn blocks that
turn until the callback completes or faults, exactly as in Orleans. `[Reentrant]` can allow other
eligible calls to interleave, but does not make this await one-way; use `[OneWay]` or do not await
the returned task when fire-and-forget behavior is required.

`[RpcMethod(DeliveryMode = ...)]` controls the callback transport channel:

- `ReliableOrdered` is the default. Admitted callbacks execute in receive order.
- `Reliable` retries transport delivery but can arrive and execute in a different order.
- `Unreliable` is best effort and can be lost or reordered.

The client executes callbacks sequentially per observer. Different observers have independent
queues. `RpcClientOptions.MaxPendingObserverCallbacks` bounds each queue (default `1024`, must be
positive), counting the executing callback. If the bound is reached, the new callback is rejected
and logged at Error instead of blocking the receive loop or growing memory without limit. Keep
observer methods short and offload expensive work. A one-way callback exception is logged and the
next queued callback still runs; an awaited callback exception is returned to its caller while the
queue continues.

Delivery guarantees end at queue admission. Callbacks rejected for overload or lost with an
unreliable transport are not replayed. Overload is transient: its typed rejection does not remove
the server route, so later callbacks are admitted after capacity returns.

After `DeleteObjectReference` or client stop returns, the local route is unregistered and no new
callback is admitted to, or dequeued from, that observer's queue. A callback which was already
dequeued before that return may still enter or finish application code afterwards. It cannot be
forcibly cancelled, and shutdown does not wait indefinitely for it to return. Keep observer
methods short and arrange their own cooperative shutdown when they can block. This is the same
non-blocking lifecycle boundary as Orleans' `DeleteObjectReference`.

Awaited callbacks use an Orleans invokable-specific response timeout when one is set; otherwise
they use `RpcServerOptions.ObserverResponseTimeoutMs` (30 seconds by default). A timeout faults the
awaiting grain with `TimeoutException`. A disconnected connection, deleted/stopped target, unknown
target, or overload rejection faults it promptly with a descriptive error instead of waiting for
the timeout. A late response after a timeout or disconnect is ignored.

## Validation and security boundary

Server-initiated invocations are admitted only after the protocol-v4 handshake is validated for the
exact physical connection which delivered them. Before
deserializing or running application code, the client requires an exact live object id and an exact
registered `GrainInterfaceType`. It then requires a locally known Orleans-generated `IInvokable`
type for an exact supported observer method on that same `IGrainObserver` interface. The client's
derived response expectation from the method return type and `IRequest.Options` must exactly equal
the request flag; invokable-supplied metadata alone is not trusted.

Unknown/deleted ids, interface mismatches, malformed or non-invokable payloads, non-observer
methods, pre-handshake callbacks, and callback-queue overflow are logged at Error and invoke no
application code. When the connection is usable, the client returns a reliable-ordered rejection
diagnostic. The diagnostic has a closed reason kind: only definitive unknown/stopped target kinds
remove the stale route; overload and malformed/interface-mismatch failures are non-destructive.

The server learns observer routes only from a validated handshake snapshot or a direct observer
reference argument on an authorized, handshaken client request. Arbitrary add controls are rejected.
`RpcServerOptions.MaxObserverRegistrationsPerConnection` bounds both replay snapshots and authorized
request registration (default `1024`, must be positive). The observer id's client segment must
exactly match that connection's `RpcClientOptions.ClientId`. Registrations are connection-scoped and
are removed atomically when the connection closes. A grain can retain a stale application-level
observer proxy after disconnect, but invoking it is a logged, immediate drop and cannot stall the
grain turn.

Treat `RpcClientOptions.ClientId` as a connection identity and configure unique values for clients.
Observer scopes are random, but duplicate client ids weaken route isolation.

## Reconnection semantics

Every initial and reconnect handshake includes a snapshot of live local observer ids. The server
validates and binds the snapshot to the replacement connection before acknowledging it. If a
transient transport loss leaves the server process, grain activation, and its subscription
collection alive, callbacks resume through the same observer reference without another
`Subscribe` call.

Callback admission for the replacement physical connection begins as soon as the acknowledgment's
protocol and contract hashes validate, before the client awaits manifest refresh; the public
`Connected` event remains delayed until the whole handshake finishes. A delete racing snapshot
construction is reconciled after acknowledgment, so the snapshot cannot resurrect an idle route.

The framework cannot replay an opaque application call such as `grain.Subscribe(observer)`. If a
server restart or activation loss discarded the grain's subscription state, subscribe again from
or after `Connected(IsReconnection = true)`. Async-enumerable streams likewise remain
application-restarted. See [CONNECTION-RESILIENCE.md](CONNECTION-RESILIENCE.md).

## Wire format and coexistence

Protocol version 4 adds a response-expectation flag to observer invocation and uses the existing
`RpcResponse` message for correlated client-to-server callback results and failures. Observer
registration, invocation, and rejection use bytes 9–11; bytes 6–8 remain reserved for the retired
push-streaming protocol. Version-3 and earlier peers fail the handshake.

Generated invokables carry typed observer references through an RPC-owned surrogate. During an
isolated RPC serialization session it binds through keyed `"rpc"` services. Outside that scope it
uses the ordinary unkeyed Orleans factory, so adding Granville RPC to a process containing a stock
Orleans client does not replace Orleans reference binding.

## Tests

`test/Rpc/Orleans.Rpc.Tests/ObserverTests.cs` covers ordered push, unsubscribe and delete, one-way
and two-way callbacks, returned values and callback exceptions, disconnected callback failure,
two-client response isolation, forged ids and invokables, reconnect/delete/generation races,
bounded overload recovery, blocked-callback shutdown, weak-target cleanup, delivery-mode routing,
API validation, registration caps, and address shape.
`DiCoexistenceTests` covers stock-Orleans/keyed-RPC serializer coexistence, and
`ReferenceBindingTests` pins the unsupported server-side object-reference APIs.
