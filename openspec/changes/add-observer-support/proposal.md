# Change: Add `IGrainObserver` support over Granville RPC

## Why

Granville RPC cannot currently express Orleans' standard server-push pattern:
`RpcClusterClient.CreateObjectReference<T>` throws `NotSupportedException`, and
`OutsideRpcClient.OnDataReceived` has no server-initiated invocation path. The UDP transport is
already duplex, so this gap forces the Shooter sample to retain a polling fallback even though its
`GameObserver` is already a plain `IGrainObserver` implementation.

This is ROADMAP item WP1.9. It builds on WP1.1's serialized-invokable dispatch, WP1.3's connection
state machine, WP1.5's activation turns, and WP2.1b's public-Orleans-API fork-exit boundary.

## What Changes

- Add a client-side observer object directory backing
  `CreateObjectReference<TGrainObserverInterface>` and `DeleteObjectReference<TGrainObserverInterface>`.
  It follows Orleans' validation/lifetime semantics and observer address shape
  (`sys.client/<client-id>+<observer-id>`) without referencing Orleans' internal `ClientGrainId`,
  `ObserverGrainId`, or `InvokableObjectManager` types.
- Add an RPC-aware observer-reference surrogate codec so generated invokables can carry typed
  observer references. In co-hosted processes it selects the keyed `"rpc"` grain factory only for
  isolated RPC serialization and preserves the host Orleans serializer behavior outside that scope.
- Add server-to-client observer invocation messages over the existing connection. The server
  serializes the generated `IInvokable`; the client validates the target against its local directory,
  binds the invokable to the registered object, and dispatches it on a per-observer ordered queue.
- Add a per-connection server observer registry. Registrations are learned from observer references
  carried by authenticated/handshaken client requests, can be explicitly removed when an object
  reference is deleted, are replayed in a reconnect handshake, and are torn down with the connection.
- Define delivery semantics: observer methods are Orleans-style `void` one-way callbacks; the grain
  turn is not held while the client executes them. `[RpcMethod(DeliveryMode = ...)]` selects the
  transport channel. `ReliableOrdered` preserves receive order; `Reliable` is reliable but may
  reorder; `Unreliable` is best effort. Client dispatch is sequential per observer and bounded;
  overflow, unknown targets, callback exceptions, and disconnected targets are loud diagnostics,
  never unbounded memory growth or a stalled grain turn.
- Fail closed for server-initiated calls: only an exact, live object id and its registered observer
  interface are invokable. Unknown/deleted ids, mismatched interface ids, non-observer invokables,
  and callbacks received before handshake validation are rejected and logged without invoking
  application code.
- **MODIFY** `rpc-client-resilience`: live framework-owned observer address registrations are
  automatically replayed during a reconnect handshake. This restores callbacks when server
  activation/subscription state survived a transient transport loss. Application subscription calls
  remain the application's responsibility after a server restart because the framework cannot infer
  or replay opaque `grain.Subscribe(observer)` calls whose activation state was lost.
- Bump the wire protocol version from 2 to 3 so peers lacking the observer registration/invocation
  messages fail the handshake instead of silently accepting observer references they cannot serve.

## Impact

- Affected specs: new `rpc-observers`; modified `rpc-client-resilience` and
  `rpc-contract-validation`
- Affected code:
  - `src/Rpc/Orleans.Rpc.Abstractions/`: protocol messages/version, observer addressing and
    serialization support, bounded callback option
  - `src/Rpc/Orleans.Rpc.Client/`: object directory, factory APIs, validated callback dispatch,
    reconnect registration replay
  - `src/Rpc/Orleans.Rpc.Server/`: per-connection registry, registration lifecycle, observer-aware
    server reference runtime, callback send path
  - `src/Rpc/docs/CONNECTION-RESILIENCE.md` and a focused observer-support document
  - `test/Rpc/`: observer integration, validation, disconnect, reconnect, and keyed-DI tests
- No upstream Orleans files are modified and no new Orleans-internal API dependencies are added.

## Shooter acceptance and deferred cleanup

The existing `Shooter.Client.Common.GameObserver : IGameObserver` and
`IGameObserver : IGrainObserver` become directly usable; the Phase 4 migration does not need a
Shooter-specific callback abstraction. Once migrated, the following workaround code becomes
deletable (actual Shooter edits remain deferred to Phase 4):

- the `NotSupportedException` observer fallback in `GranvilleRpcGameClientService.ConnectPlayer`
- `_chatPollingTimer`, `_lastChatPollTime`, `StartChatPolling`, `PollChatMessages`, their disposal and
  zone-transition restart branches
- the sender-local chat echo whose comment says it exists because RPC observers might not work
- if no other consumer remains, `IGameGranule.GetRecentChatMessages` and the server-side recent-chat
  history retained solely for polling

The `GameObserver` class, `IGameObserver`, and the normal `Subscribe`/`Unsubscribe` grain methods stay:
they are the intended plain Orleans observer pattern, not workaround code.
