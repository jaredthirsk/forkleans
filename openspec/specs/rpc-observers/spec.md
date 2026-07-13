# rpc-observers Specification

## Purpose

Define Granville RPC's client-observer addressability, callback delivery, lifecycle, validation,
reconnection, and keyed-Orleans coexistence guarantees.

## Requirements
### Requirement: Client Object Reference Directory

The RPC client SHALL implement `IGrainFactory.CreateObjectReference<TObserver>` and
`DeleteObjectReference<TObserver>` using a local object directory. `CreateObjectReference` SHALL
require `TObserver` to be an `IGrainObserver` interface implemented by the supplied local object,
SHALL reject grain instances and existing grain references, SHALL require every observer method to
return `void`, and SHALL return a generated typed RPC reference. Each creation SHALL mint a distinct
observer id and hold the implementation weakly, following Orleans object-reference lifetime
semantics. `DeleteObjectReference` SHALL accept only a live observer reference created by the same
client, remove it exactly once, and reject raw implementations, foreign references, non-observer
references, and already-deleted references.

Observer references SHALL use Orleans' addressing shape: grain type `sys.client` and key
`<RpcClientOptions.ClientId>+<random observer scope>`. The implementation SHALL construct and parse
that shape using public Orleans APIs and SHALL NOT add a dependency on Orleans-internal observer,
client, placement, or object-manager types.

#### Scenario: Create and delete a typed observer reference

- **WHEN** a local object implements a void-method `IGrainObserver` interface and the application
  creates an object reference
- **THEN** the client returns a typed generated proxy whose grain id has the configured client-id
  segment plus a random observer-id segment
- **AND WHEN** the application deletes that returned reference
- **THEN** the directory removes it and a second deletion fails loudly

#### Scenario: Invalid object reference inputs fail loudly

- **WHEN** creation is attempted with an object which does not implement the requested interface,
  a grain instance, an existing grain reference, or an observer interface with a non-void method
- **THEN** creation throws a descriptive argument or unsupported-shape exception and no directory
  entry is added

### Requirement: Observer References Serialize Through the RPC Keyed Boundary

Observer references carried in generated invokables SHALL serialize as an RPC-owned surrogate
containing their `GrainId` and `GrainInterfaceType`, and SHALL deserialize through the keyed `"rpc"`
`IGrainFactory` during isolated RPC serialization. In a process co-hosting stock Orleans, the codec
SHALL preserve ordinary Orleans reference binding outside isolated RPC serialization and SHALL NOT
replace or capture the unkeyed Orleans factory. The codec SHALL use public Orleans serialization and
reference APIs only.

#### Scenario: Observer reference reaches an RPC grain in a co-hosted process

- **WHEN** a host contains both unkeyed Orleans services and keyed `"rpc"` services and an RPC client
  passes a typed observer reference to an RPC grain
- **THEN** the server deserializes that argument as an RPC server reference bound to the keyed RPC
  runtime
- **AND** ordinary Orleans serialization outside the RPC payload scope continues to use Orleans'
  unkeyed reference binding

### Requirement: Server-to-Client Invokable Dispatch Uses the Existing Connection

When a server invokes a registered observer reference, it SHALL serialize the Orleans-generated
`IInvokable` with one isolated serializer session and send an observer invocation over the existing
duplex RPC connection registered for that observer id. The client SHALL deserialize the invokable,
bind it to the registered local object, and invoke it using the same generated-invokable machinery as
client-to-server dispatch. Observer callbacks SHALL NOT establish a new connection. The wire protocol
SHALL distinguish observer registration, invocation, and rejection messages from unary RPC
requests/responses.

#### Scenario: Subscribed client receives a pushed callback

- **WHEN** a client passes an observer reference to a grain subscription method and the grain later
  invokes a method on that reference
- **THEN** the registered local object receives the callback over the same RPC connection without
  polling or opening a reverse connection

#### Scenario: Two clients receive independent callbacks

- **WHEN** two clients register distinct observer references with one grain and the grain notifies
  both
- **THEN** each callback is routed only to the connection and local object identified by its own
  observer id

### Requirement: Observer Callback Delivery and Activation-Turn Semantics

RPC observer methods SHALL be Orleans-style `void` one-way callbacks. Calling an observer from
inside a WP1.5 grain turn SHALL return after serialization and transport enqueue and SHALL NOT wait
for client execution, client queue capacity, a network acknowledgment, a reconnect, or a callback
result. Send failures SHALL be observed and logged on a background path.

`RpcMethodAttribute.DeliveryMode` on the observer method SHALL select the callback transport mode,
defaulting to `ReliableOrdered`. A client SHALL dispatch admitted callbacks sequentially per
observer. `ReliableOrdered` callbacks SHALL execute in send order; `Reliable` callbacks SHALL be
reliably transported but may execute in arrival order different from send order; `Unreliable`
callbacks MAY be lost or reordered. The per-observer pending queue SHALL be bounded by a validated
positive option. If the queue is full, the new callback SHALL be rejected and logged rather than
blocking the receive loop or growing memory without bound, and that transient rejection SHALL NOT
remove the live server route. Callback exceptions SHALL be logged and SHALL NOT poison subsequent
callbacks. After `DeleteObjectReference` or client stop returns, the route SHALL be unregistered
and no new callback SHALL be admitted or dequeued. A callback which was already dequeued MAY still
run to completion in application code after that return; it is not forcibly cancelled and SHALL
NOT make client shutdown wait indefinitely. This matches Orleans'
`DeleteObjectReference` lifecycle boundary.

#### Scenario: Slow observer cannot stall its grain

- **WHEN** a local observer callback blocks or its bounded queue fills while the server grain sends
  more callbacks
- **THEN** the server grain turn completes without waiting for that client
- **AND** the client preserves bounded memory, logs rejected overload callbacks, and continues
  processing later callbacks when capacity returns

#### Scenario: Callback exception does not poison ordering queue

- **WHEN** one callback throws from the local observer implementation and a later callback is queued
- **THEN** the first failure is logged and the later callback is still invoked

### Requirement: Per-Connection Observer Registry and Cleanup

The server SHALL maintain observer registrations per live handshaken connection. It SHALL validate
that every registered observer id's client segment matches that connection's handshaken client id,
register observer references only after authorizing the request which carried them, and remove
explicit deregistrations. Arbitrary add controls SHALL be rejected. Handshake snapshots and
authorized request registrations SHALL be atomically bounded per connection by the validated
positive `RpcServerOptions.MaxObserverRegistrationsPerConnection`. When a connection closes or is
disposed, the server SHALL atomically remove all observer ids owned by it. Invoking an unregistered
or disconnected observer SHALL be a non-blocking logged drop and SHALL NOT stall the calling grain
turn. On reconnect, the client SHALL reconcile the exact observer snapshot sent in the handshake:
an observer deleted after snapshot capture SHALL be explicitly deregistered before reconnect
completion so that the snapshot cannot resurrect its route.

#### Scenario: Disconnected client is cleaned up

- **WHEN** a client with registered observers disconnects or dies
- **THEN** all of that connection's observer registry entries are removed
- **AND** a later grain notification does not wait for or send to the dead connection

#### Scenario: Unsubscribe stops application delivery

- **WHEN** an application passes its observer reference to the grain's unsubscribe method and the
  grain removes it from its subscription collection
- **THEN** subsequent grain notifications do not produce callbacks for that observer

#### Scenario: Delete racing reconnect does not resurrect a route

- **WHEN** an observer is deleted after its id is captured for a reconnect handshake but before the
  handshake acknowledgment is fully processed
- **THEN** the client deregisters that replayed id before reconnect completion and the server does
  not retain the stale route

### Requirement: Server-Initiated Calls Are Exact-Target Validated

The client SHALL admit server-initiated observer invocations only after that exact physical
connection's protocol and contract handshake has been validated and only for an exact live object
id in its local directory. The message interface id and deserialized invokable interface/method
SHALL match the interface registered for that object, the method SHALL be a `void` observer method,
and the concrete invokable type SHALL be a locally known Orleans-generated invokable for that
interface/method. Unknown or deleted ids, interface mismatches, non-observer/non-invokable payloads,
and pre-validation callbacks SHALL be rejected at Error level without invoking application code.
When the connection remains usable, the client SHALL send a reliable-ordered rejection diagnostic
with a closed reason kind. The server SHALL remove a route only for definitive unknown/stopped-target
kinds; overload and validation failures SHALL be non-destructive. If the weak target disappears
after queue admission, the client SHALL remove the exact local entry and report the stale target.

#### Scenario: Unknown object id is rejected

- **WHEN** the server sends an observer invocation addressed to an object id which the client never
  registered or already deleted
- **THEN** the client logs a loud rejection, invokes no local object, and reports the stale id to the
  server

#### Scenario: Registered id cannot be used with another interface

- **WHEN** a server invocation names a live observer id but carries a different interface id or an
  invokable from a different interface
- **THEN** the client rejects it and invokes no application code
