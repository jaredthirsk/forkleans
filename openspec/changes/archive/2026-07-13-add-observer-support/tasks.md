# Tasks — add-observer-support

## 1. Protocol and public configuration

- [x] 1.1 Add RPC-owned public observer-id construction/parsing matching Orleans'
      `sys.client/<client-id>+<observer-id>` shape using public Orleans value APIs only
- [x] 1.2 Add observer registration, invocation, and rejection protocol messages; reserve bytes
      6-8 and bump `RpcProtocolVersion.Current` from 2 to 3
- [x] 1.3 Add and validate `RpcClientOptions.MaxPendingObserverCallbacks` (default 1,024, positive)
- [x] 1.4 Add an RPC observer-reference surrogate codec and isolated-serialization scope which use
      the keyed `"rpc"` factory for RPC payloads without changing ordinary Orleans binding

## 2. Client object references and dispatch

- [x] 2.1 Implement the weak client object directory with per-observer bounded serial queues
- [x] 2.2 Back client `RpcGrainFactory` and `RpcClusterClient` create/delete APIs with Orleans-compatible
      validation, typed RPC proxy creation, local lifetime semantics, and remote deregistration
- [x] 2.3 Include a snapshot of live object ids in every handshake, including reconnect handshakes
- [x] 2.4 Add `OutsideRpcClient` server-initiated request handling: post-handshake admission,
      exact id/interface/invokable validation, queue dispatch, error logging, and rejection messages
- [x] 2.5 Ensure stop/dispose clears the object directory and callback work without callbacks
      executing after client shutdown

## 3. Server routing and activation interaction

- [x] 3.1 Implement the per-connection observer registry with reverse ownership sets and atomic
      cleanup on connection close/dispose
- [x] 3.2 Validate/register handshaken observer snapshots and observer-reference request arguments;
      reject ids whose client segment does not match the handshaken client identity
- [x] 3.3 Teach `RpcServerGrainReferenceRuntime` to send serialized observer invokables over the
      existing registered connection using `RpcMethodAttribute` delivery mode
- [x] 3.4 Observe/log callback send failures and client rejection controls without blocking the
      WP1.5 grain turn; keep non-observer server-reference invocation unsupported

## 4. Tests (`test/Rpc/`)

- [x] 4.1 Subscribe an observer and verify multiple server-pushed callbacks are received in order
- [x] 4.2 Unsubscribe/delete and verify subsequent server notifications do not invoke the object
- [x] 4.3 Register two clients against one grain and verify independent callback delivery
- [x] 4.4 Disconnect one client and verify its server registry entries are removed and notifying the
      remaining/stale observer set does not stall a grain call
- [x] 4.5 Inject a server callback for an unknown and mismatched object id; verify loud rejection and
      zero application invocation
- [x] 4.6 Drop/reconnect the transport without restarting the server; verify the live observer id is
      replayed automatically and the existing subscription resumes without another `Subscribe` call
- [x] 4.7 Cover `CreateObjectReference`/`DeleteObjectReference` validation and address shape,
      callback queue overflow, delivery-mode routing, and callback-exception queue continuity
- [x] 4.8 Add a keyed-DI coexistence regression proving RPC observer surrogate decoding uses the
      `"rpc"` factory while non-RPC Orleans reference binding is not replaced
- [x] 4.9 Assert the server-side `IGrainFactory` observer APIs remain clearly unsupported

## 5. Documentation and verification

- [x] 5.1 Add observer documentation covering creation/deletion, delivery/ordering/overload,
      WP1.5 turn behavior, security validation, cleanup, and reconnect semantics
- [x] 5.2 Update `src/Rpc/docs/CONNECTION-RESILIENCE.md` with automatic address-registration replay
      versus application subscription replay after lost server state
- [x] 5.3 Update ROADMAP WP1.9 and archive this change so the published
      `rpc-client-resilience`/`rpc-contract-validation` specs are modified
- [x] 5.4 Run the complete `test/Rpc/` suite and record results
- [x] 5.5 Append the WP1.9 done marker to `granville/docs/AI-PROMPTS-2026-07.md`
