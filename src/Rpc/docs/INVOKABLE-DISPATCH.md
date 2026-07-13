# Invokable-Based Method Dispatch (Introduced in Wire Protocol v2)

As of protocol version 2, Granville RPC ships Orleans' code-generated invokables over the
wire instead of a hand-computed ordinal method ID. This is the dispatch mechanism Orleans
itself uses; Granville reuses it across its UDP transport.

## How a call flows

1. A grain call goes through a Granville- or Orleans-generated proxy, which constructs the
   generated `IInvokable` for the target method — a `[GenerateSerializer]` object whose
   concrete type encodes the interface and exact method signature (overloads included) and
   whose fields are the typed arguments.
2. `RpcGrainReferenceRuntime` hands the invokable to `OutsideRpcClient.InvokeAsync`,
   which serializes it as a single polymorphic object with **one fresh
   `SerializerSession`** into `RpcRequest.InvokablePayload`. (The former
   `OutsideRpcRuntimeClient.SendRequest` fallback path was deleted with the fork exit —
   see `openspec/changes/exit-orleans-fork/`.)
3. The server (`RpcConnection.ProcessRequestAsync`) deserializes the invokable with an
   isolated session, runs the authorization filter against `invokable.GetMethod()`,
   resolves the target activation, calls `SetTarget(grainContext)` and
   `await invokable.Invoke()`.
4. The resulting Orleans `Response` (`CompletedResponse`, `Response<T>`, or
   `ExceptionResponse`) is serialized with an isolated session into `RpcResponse.Payload`.
   The client deserializes it and returns the typed result — or rethrows the grain's
   original exception for an `ExceptionResponse`.

`RpcResponse.Success`/`ErrorMessage` are used only for transport-level failures that occur
outside grain invocation (authorization denial, payload deserialization failure, activation
failure).

## What this replaced (protocol v1)

Version 1 identified methods by their index in the alphabetically-sorted interface method
list, computed independently on both sides. Any interface change silently renumbered
methods (misrouting calls), overloads could not be distinguished, and arguments were torn
out of the invokable and re-serialized into a custom `0xFF` length-prefixed envelope.
All of that machinery — the loaded-assembly scan, the hash fallback, the reflection
argument workaround, the custom framing, the server-side `MethodInfo.Invoke` and
Task-unwrapping reflection — is gone.

Protocol v2 is not wire-compatible with v1. The current protocol is v3, which retains this dispatch
format and adds observer messages; client and server must be upgraded together.

## Contract validation at handshake

The server publishes a deterministic contract hash per grain interface
(`RpcGrainManifest.InterfaceContractHashes`, computed by `RpcInterfaceContractHasher` from
the canonicalized method signatures). During handshake acknowledgment the client:

1. rejects a protocol version other than `RpcProtocolVersion.Current` (currently 3), and
2. compares the server's hash for every interface the client has loaded locally
   (`RpcContractValidator`); any difference fails the connection with an
   `RpcContractMismatchException` naming each mismatched interface and both hashes.

Interfaces known to only one side are ignored — clients may use a subset of the server's
surface. The server additionally refuses requests on connections that have not completed a
current-version handshake.

## Session isolation

Client and server are independent Orleans runtimes, so Orleans' reference-tracking
serializer sessions must never span messages. Every payload (invokable and response) is
serialized and deserialized with a fresh session from `RpcSerializationSessionFactory`
(consolidated in `Granville.Rpc.Abstractions`). See
[serialization/ISOLATED-SERIALIZATION-SESSIONS.md](serialization/ISOLATED-SERIALIZATION-SESSIONS.md)
for the background; note that the per-argument `0xFF` framing described in older documents
was removed in v2 — one session per message provides the same isolation for a single
serialized object.

## Requirements on deployments

- Client and server must reference the same grain interface assembly (the generated
  invokable codecs live there). This was already required in v1 for argument and result
  types; the handshake hash check now turns violations into an immediate, descriptive
  failure instead of misbehavior mid-call.
- Grain exceptions propagate with their original type when the exception type is available
  on the client; unknown exception types fall back to Orleans' standard fallback exception.

## Known follow-ups

- ~~The `IAsyncEnumerable` streaming path (`RpcAsyncEnumerableRequest`) still carries a
  `MethodId` field~~ — resolved by ROADMAP 1.8 (openspec `rework-async-enumerable-streaming`):
  streaming now rides this same invokable dispatch via Orleans' pull-based enumeration, and
  the ordinal-carrying push protocol was deleted. See
  [ASYNC-ENUMERABLE-STREAMING.md](ASYNC-ENUMERABLE-STREAMING.md).
- Delivery-mode selection per method (`[RpcMethod(DeliveryMode = …)]`, ROADMAP 1.2) builds
  directly on this change via `invokable.GetMethod()` attribute lookup.
