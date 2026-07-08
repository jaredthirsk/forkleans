# Change: Replace ordinal method-ID dispatch with Orleans generated invokables over the wire

## Why

RPC requests currently carry `MethodId = index of the method in the alphabetically-sorted
interface method list`, computed independently on client (`RpcGrainReferenceRuntime.GetMethodId`,
which scans all loaded assemblies and falls back to `Math.Abs(methodName.GetHashCode()) % 100`)
and server (`RpcConnection.InvokeGrainMethodAsync`). Any interface change silently renumbers
methods — a wire-protocol break with no error, just misrouted calls. Overloads cannot be
distinguished at all (lookup is by name only). Arguments are extracted from the proxy's invokable
via `GetArgument` plus a reflection workaround, re-serialized into a hand-rolled `0xFF`-framed
envelope, and the server dispatches via `MethodInfo.Invoke` with manual Task/ValueTask unwrapping.

The right mechanism is already in hand: the client intercepts calls at
`IGrainReferenceRuntime.InvokeMethodAsync(GrainReference, IInvokable request)` — `request` *is*
Orleans' code-generated, `[GenerateSerializer]`-annotated invokable carrying the method identity
and typed argument fields. Serializing it directly gives type-safe dispatch, correct overload
handling, typed exception propagation, and deletes the entire fragility cluster.

This is ROADMAP item 1.1 (critical-review D1 + D2), the gate for everything else in Phase 1.

## What Changes

- **BREAKING (wire protocol)**: `Protocol.RpcRequest` replaces `MethodId`, `Arguments`, and
  `ReturnTypeName` with a single `InvokablePayload` (the Orleans generated invokable serialized
  with one isolated session). `GrainId`, `InterfaceType`, `TimeoutMs`, and `TargetZoneId` are
  retained. Protocol version bumps 1 → 2; mixed-version peers fail loudly at handshake.
- Client (`RpcGrainReferenceRuntime`): serializes the invokable and sends it. Deletes
  `GetMethodId` (assembly scan + hash fallback) and `GetMethodArguments` (reflection workaround).
  `RpcGrainReference.InvokeRpcMethodAsync(methodId, args)` and the two
  `OutsideRpcClient.InvokeRpcMethodAsync<T>(…, int methodId, object[] args)` overloads are deleted.
- Server (`RpcConnection`): deserializes the invokable, authorizes via `invokable.GetMethod()`,
  resolves the activation, calls `SetTarget(grainContext)` and `await Invoke()`, and returns the
  Orleans `Response` object serialized with an isolated session. Deletes the ordinal method table,
  `MethodInfo.Invoke` dispatch, Task/ValueTask-unwrapping reflection, `DeserializeArguments`,
  `CreateOrleansMessage`, and `MethodRequest`.
- Serialization: keeps `RpcSerializationSessionFactory`'s session-isolation policy (one fresh
  session per message); deletes the custom `0xFF` per-argument framing and the `0x00` result
  marker byte. The duplicated factory class (client + server copies) consolidates into
  `Orleans.Rpc.Abstractions`.
- Handshake: server publishes a per-interface contract hash in `RpcGrainManifest`; the client
  verifies hashes for every interface it knows locally and fails the connection with a descriptive
  `RpcContractMismatchException` on mismatch.
- Typed exceptions: grain exceptions propagate as serialized `ExceptionResponse` instead of
  `Exception("RPC call failed: " + message)` strings.
- Tests: dispatch correctness including overloads, typed exception propagation, contract-mismatch
  rejection, and a regression test proving interface-method insertion/reordering can no longer
  misroute calls.

Out of scope (unchanged): the `IAsyncEnumerable` streaming path (`RpcAsyncEnumerableRequest` keeps
its `MethodId` field; it has no external callers and is tracked as follow-up work), delivery-mode
wiring (ROADMAP 1.2), reconnection (1.3), and observer registration.

## Impact

- Affected specs: `rpc-method-dispatch` (new), `rpc-contract-validation` (new)
- Affected code (all under `/src/Rpc/` — no upstream Orleans files are touched):
  - `Orleans.Rpc.Abstractions/Protocol/RpcMessage.cs` (`RpcRequest`, `RpcHandshake(Ack)`, `RpcGrainManifest`)
  - `Orleans.Rpc.Abstractions` (new: contract hasher, `RpcContractMismatchException`, shared session factory)
  - `Orleans.Rpc.Client/Runtime/RpcGrainReferenceRuntime.cs`, `RpcGrainReference.cs`,
    `OutsideRpcClient.cs`, `RpcSerializationSessionFactory.cs` (deleted after consolidation)
  - `Orleans.Rpc.Server/RpcConnection.cs`, `RpcServer.cs`, `MethodRequest.cs` (deleted),
    `RpcSerializationSessionFactory.cs` (deleted after consolidation)
  - `Orleans.Rpc.Security/Authorization/RpcAuthorizationContext.cs` (drop `MethodId`, rely on `Method`)
  - `test/Rpc/` test projects (new dispatch/contract tests)
  - `/src/Rpc/docs/` protocol and serialization docs refreshed
- Wire compatibility: none with protocol v1 (pre-change builds). Client and server must be
  upgraded together; the version/hash handshake turns skew into a loud, descriptive failure
  instead of misrouted calls. Acceptable pre-alpha per ROADMAP Phase 1.
