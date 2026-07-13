# Design — `IGrainObserver` support over Granville RPC

## Context

Client-to-server RPC already transmits Orleans-generated `IInvokable` objects over a duplex UDP
connection. A deserialized invokable is bound to an RPC activation and executed under WP1.5's
per-activation gate. The missing reverse path is addressability: the client has no local object
directory, the server cannot bind an observer reference to the connection which supplied it, and
the client receive loop recognizes responses/handshakes/heartbeats only.

Constraints:

- RPC-owned Orleans services stay behind the `"rpc"` DI key so co-hosted stock Orleans services are
  not replaced.
- Only public Orleans APIs may be used. In particular, this change must not reference internal
  `ClientGrainId`, `ObserverGrainId`, `InvokableObjectManager`, `ClientGrainContext`, or placement
  types; WP2.1b must be able to consume stock `Microsoft.Orleans.*` packages unchanged.
- Upstream Orleans source files remain untouched.
- The existing connection and transport are reused; observers do not open a reverse connection.

## Goals / Non-Goals

- Goals: Orleans-shaped object references; duplex one-way callbacks; deterministic cleanup;
  bounded/ordered local dispatch; explicit delivery/loss semantics; automatic address-registration
  replay after transient reconnect; loud rejection of server-selected unknown targets.
- Non-goals:
  - Replaying arbitrary application calls such as `grain.Subscribe(observer)` after a server restart.
  - Awaited request/response callbacks on `IGrainObserver`; this change implements the Orleans
    observer shape (`void`, inherently one-way generated requests).
  - Server-local object references or server-to-server RPC. The server `IGrainFactory` observer APIs
    remain unsupported; the feature is specifically server-to-connected-client push.
  - Migrating the Shooter sample in this work package.

## Decisions

### D1. Reproduce Orleans' address shape using public value types

Each client owns one stable client-id segment from `RpcClientOptions.ClientId`. An observer id is a
public `GrainId` with type `GrainTypePrefix.ClientGrainType` and key bytes:

```
<client-id> + '+' + <random-guid observer scope>
```

This matches Orleans' `sys.client/<client-id>+<observer-id>` addressing shape while using only
public `GrainId`, `GrainType`, `IdSpan`, `GrainTypePrefix`, and grain-key helpers. An RPC-owned
parser validates the type, separator, non-empty segments, and expected client id.

`CreateObjectReference<T>` mirrors Orleans:

- `T` must be an interface assignable to `IGrainObserver` and the object must implement it;
- a grain instance or an existing `GrainReference` is rejected;
- each call mints a distinct id, stores a weak reference to the local object, and returns a typed
  proxy from the keyed RPC `GrainReferenceActivator`;
- every observer method must return `void`, making delivery behavior explicit at creation time.

`DeleteObjectReference<T>` accepts the RPC observer reference (not the original implementation),
requires that it belongs to this client's directory, removes it once, and rejects foreign, raw,
already-deleted, or non-observer references.

### D2. Use an RPC-aware surrogate codec without hijacking co-hosted Orleans

Generated invokables have observer-interface-typed fields. They therefore need reference surrogate
serialization, not serialization of proxy runtime internals. RPC adds an `ISpecializableCodec`
implemented solely with public Orleans serialization APIs and an RPC-owned surrogate containing
`GrainId` plus `GrainInterfaceType`.

The Orleans and RPC stacks can share one serializer in a co-hosted DI container, so a globally
keyed-only codec would be wrong: it would deserialize normal Orleans references through the RPC
factory. `RpcSerializationSessionFactory` therefore marks its isolated serialize/deserialize scope.
The codec chooses the keyed `"rpc"` factory only inside that scope and otherwise delegates to the
unkeyed Orleans factory. Registration order ensures the context-aware codec gets first refusal for
observer interfaces while preserving non-RPC behavior. Standalone mode's explicit unkeyed alias
continues to point at the RPC factory.

### D3. Registration is connection-scoped and precedes application dispatch

The server owns an internal registry mapping an observer `GrainId` to exactly one live
`RpcConnection`, plus the reverse set on each connection for O(n-registrations) teardown rather
than a global scan.

- During request deserialization, direct observer-reference arguments are validated against the
  handshaken client id and registered on that connection before the grain invocation begins.
- `DeleteObjectReference` removes the local entry synchronously and sends a reliable-ordered
  deregistration control message to connected servers on a best-effort background path. Local
  rejection is authoritative even if the control message races a disconnect.
- A reconnect handshake carries a snapshot of all live local observer ids. The server validates and
  registers them on the replacement connection before sending its reliable-ordered acknowledgment.
- Connection close/disposal atomically removes every registry entry owned by that connection.

Registering references discovered in invokable arguments closes the synchronous API race: a
`CreateObjectReference` immediately followed by `await grain.Subscribe(reference)` cannot overtake
an asynchronous registration control message.

### D4. Observer invocation is a one-way generated invokable on the existing connection

When a server-created reference has an RPC observer id, `RpcServerGrainReferenceRuntime.InvokeMethod`
serializes the generated `IInvokable` with one isolated session, resolves
`RpcMethodAttribute.DeliveryMode`, and asks the registry to send an `RpcObserverRequest` over the
registered connection. Non-observer server references retain their current clear
`NotSupportedException`; the async runtime entry points reject observer calls because this change
supports only Orleans-style `void` callbacks.

The runtime returns after serialization and transport enqueue. It observes/logs the send task in the
background. Therefore a callback issued inside a WP1.5 grain turn does not wait for client execution,
network acknowledgment, reconnect, timeout, or a slow callback queue. A disconnected/unregistered
target is logged and dropped immediately, so a stale `ObserverManager` entry cannot stall the grain.

Wire bytes 6-8 remain reserved for the retired streaming protocol. Observer registration,
invocation, and rejection use new message bytes beginning at 9; the protocol version becomes 3.

### D5. Client dispatch is exact-target, sequential, and bounded

The callback receive path is admitted only after the connection's handshake was validated. Before
deserializing/executing application code it requires:

1. an exact live `GrainId` in the local object directory;
2. the message `GrainInterfaceType` to equal the entry's registered interface;
3. the deserialized value to be an `IInvokable` whose interface is that registered observer
   interface and whose method returns `void`.

Any failure logs at Error level, does not call application code, and sends a reliable-ordered
`RpcObserverRejection` diagnostic to the server when possible. The server logs the rejection and
removes that stale id from the sending connection's registry. This is a diagnostic/control path,
not an awaited callback response.

Each directory entry has a serial task queue, matching Orleans' per-local-object ordered message
pump. `RpcClientOptions.MaxPendingObserverCallbacks` bounds queued callbacks (default 1,024,
validated positive). The receive loop never waits for application code. If the queue is full, the
new callback is rejected and logged rather than blocking receive processing or growing memory
without bound. Callback exceptions are logged and the queue continues with the next item.

Delivery guarantees are end-to-end only to queue admission:

- `ReliableOrdered` (default) uses the transport's ordered reliable channel and the per-observer
  serial queue, so admitted callbacks execute in send order.
- `Reliable` retries transport delivery but permits arrival/execution reordering.
- `Unreliable` is best effort and may be lost or reordered.
- All modes are fire-and-forget from the grain's perspective. There is no callback result and no
  automatic replay after a callback has been rejected for overload or after a connection is gone.

### D6. Reconnect automatically restores addressability, not lost application state

The framework can replay what it owns: the live object directory snapshot. It cannot infer that a
specific grain method represented a durable subscription, nor recreate activation memory lost in a
server process restart.

- If only the transport connection is replaced and the server/grain activation survives, handshake
  replay rebinds the same observer ids to the new connection. Existing subscriptions resume without
  another `Subscribe` call.
- If the server process/activation was lost, its `ObserverManager` state was lost too. The
  application uses `Connected(IsReconnection = true)` to call `Subscribe` again. Streams likewise
  remain application-restarted.

The published `rpc-client-resilience` requirement and connection-resilience documentation are
updated to state this split explicitly.

## Risks / Trade-offs

- **A sync delete cannot await remote deregistration.** Local removal is immediate and secure;
  remote cleanup is a reliable-ordered background control send and is guaranteed on connection
  teardown. Unknown-id rejection also self-heals stale server entries.
- **A bounded queue can reject a reliably transported callback.** The alternative is unbounded
  memory or blocking the receive loop. The limit and diagnostic make overload explicit; applications
  should keep observer methods short and offload long work.
- **The server may retain an application-level observer reference after disconnect.** The registry
  entry is removed immediately, so invocations are cheap drops and never wait. Orleans'
  `ObserverManager` expiry or an application unsubscribe removes the higher-level subscription.
- **Duplicate configured client ids weaken routing isolation.** Registrations still contain random
  observer scopes, but operators must treat `RpcClientOptions.ClientId` as a connection identity.
  The server validates every registered observer id against the handshaken client id.
- **Context-sensitive serialization is subtle.** Tests cover standalone and co-hosted keyed DI,
  including that ordinary Orleans reference binding remains unkeyed outside RPC serialization.

## Migration Plan

The public API methods change from throwing to working; existing callers need no source changes.
Protocol version 3 deliberately rejects mixed old/new peers. Rollback requires reverting both peers
to protocol version 2; no persistent data is involved.

## Open Questions

- None blocking. Awaited callback methods could be a separate capability with correlated responses,
  timeout semantics, and an explicit decision about holding grain turns; they are intentionally not
  smuggled into Orleans' one-way `IGrainObserver` surface here.
