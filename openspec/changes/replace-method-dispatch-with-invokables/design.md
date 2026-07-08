# Design: Invokable-based RPC dispatch

## Context

Granville RPC intercepts grain calls at `IGrainReferenceRuntime.InvokeMethodAsync(GrainReference,
IInvokable, InvokeMethodOptions)`. Both Granville- and Orleans-generated proxies reach this point
(`RpcGrainReferenceActivatorProvider` wires proxies to the RPC runtime), so every call already
holds the generated invokable — a `[GenerateSerializer]` object whose concrete type encodes the
interface + method (including overloads) and whose fields are the typed arguments. Today that
object is discarded in favor of a hand-computed ordinal `MethodId` and an `object[]` of arguments
re-serialized into a custom `0xFF`-framed envelope; the server re-derives the same ordinal table
via reflection and dispatches with `MethodInfo.Invoke`.

Constraints:
- Client and server are **independent Orleans runtimes**: no shared reference-tracking session
  state may leak between messages (the insight behind `RpcSerializationSessionFactory` — keep it).
- Both sides must reference the same grain-interface assembly; this is already required today for
  argument/result types and is what makes invokable codecs available on both sides.
- No upstream Orleans files may change; everything lives under `/src/Rpc/`.
- RPC coexists with Orleans in one DI container via keyed ("rpc") services — unchanged here.

## Goals / Non-Goals

- Goals: stable method identity on the wire; correct overload dispatch; delete the
  assembly-scan/hash-fallback/reflection-workaround/custom-framing cluster; loud handshake-time
  failure on contract mismatch; typed exception propagation.
- Non-Goals: reconnection (1.3), delivery-mode wiring (1.2), turn-based execution (1.5),
  `IAsyncEnumerable` path rework, `CancellationToken` propagation (unsupported today, unsupported
  after), backward wire compatibility with protocol v1.

## Decisions

### 1. Request payload = the serialized invokable

`RpcRequest` drops `MethodId` (`Id(4)`), `Arguments` (`Id(5)`), `ReturnTypeName` (`Id(7)`) and
gains `byte[] InvokablePayload`. Retained: `GrainId` (activation lookup), `InterfaceType`
(connection routing + diagnostics), `TimeoutMs` (populated from
`invokable.GetDefaultResponseTimeout()` when present, else the existing 30 s default),
`TargetZoneId` (zone routing). Field ids are renumbered; protocol v2 is not wire-compatible with
v1, which is enforced at handshake (Decision 4), so renumbering is safe.

The invokable is serialized as `object` (polymorphic, so the concrete generated type travels in
the payload) with **one fresh `SerializerSession` per message**. Orleans generated invokables
carry compound type aliases, so the type reference is compact and resolves on any runtime that
loads the same interface assembly — no assembly scanning.

- Alternative considered: serialize per-argument with the existing `0xFF` framing and keep
  `MethodId`. Rejected — that is the current design; the framing exists only because arguments
  were torn out of the invokable in the first place.
- Alternative considered: name-based method identity (interface name + method name + parameter
  type names). Rejected — reimplements what the generated invokable type already encodes, still
  needs custom argument framing, still can't lean on Orleans codegen for versioning.

### 2. Response payload = the serialized Orleans `Response`

`invokable.Invoke()` returns `ValueTask<Response>`. The server serializes that `Response`
(`Response.Completed`, `Response<T>`, or `ExceptionResponse`) as `object` with a fresh session
into `RpcResponse.Payload`. The `0x00` marker byte is dropped — v2 payloads are always a single
Orleans-serialized object. The client deserializes the `Response`; an `ExceptionResponse`
rethrows the original (typed) grain exception instead of today's
`Exception($"RPC call failed: {message}")`.

`RpcResponse.Success`/`ErrorMessage` remain for *transport-level* failures that occur before or
outside grain invocation (authorization denial, payload deserialization failure, activation
failure), where no `Response` object exists.

### 3. Server dispatch: deserialize → authorize → SetTarget → Invoke

`RpcConnection.ProcessRequestAsync` becomes:

1. Deserialize `InvokablePayload` to `IInvokable` (isolated session). Failure → error response
   naming the interface/grain — a contract-skew symptom, pointed at by the error text.
2. Authorization filter (when configured) runs against `invokable.GetMethod()` /
   `GetInterfaceType()` — no ordinal table, and no activation is created just to resolve the
   method (today's `ResolveInterfaceAndMethodAsync` creates one as a side effect).
   `RpcAuthorizationContext.MethodId` is deleted; filters already receive the `MethodInfo`.
3. `_catalog.GetOrCreateActivationAsync(request.GrainId)` → `invokable.SetTarget(grainContext)`
   (`SimpleRpcGrainContext` implements `IGrainContext.GetTarget<T>`) → `var response = await
   invokable.Invoke()`. Generated code awaits the grain method and wraps result or exception —
   the manual Task/ValueTask/`VoidTaskResult` unwrapping reflection is deleted.
4. Serialize the `Response` per Decision 2 and send.

Deleted server-side: `InvokeGrainMethodAsync`, `ResolveInterfaceAndMethodAsync`,
`DeserializeArguments`, `CreateOrleansMessage`, `MethodRequest.cs`, `IsTaskWithResult`.

### 4. Contract validation at handshake

`RpcGrainManifest` gains `Dictionary<string, string> InterfaceContractHashes` (interface type id →
hash). The hash is computed by a shared helper in `Orleans.Rpc.Abstractions`: for a CLR interface
type, take its declared public instance methods, produce one canonical signature string per method
(`ReturnType MethodName[`arity](ParamType1,ParamType2,…)`, full type names), sort ordinally, join,
SHA-256, hex. Inherited grain interfaces hash via their own manifest entries. The canonical form is
independent of reflection enumeration order and source declaration order; it changes on any
add/remove/rename/signature change within the interface.

Flow: server computes hashes when building the manifest (`RpcServer.BuildGrainManifest`). In
`HandleHandshakeAck`, the client computes the local hash for every manifest interface it can
resolve to a local CLR type and compares. Any mismatch → `RpcContractMismatchException` listing
each mismatched interface and both hashes; the connection is failed and the exception surfaces
through the connect/wait-for-manifest path. Interfaces only one side knows are ignored (clients
may legitimately use a subset of the server's surface).

Protocol version: the `ProtocolVersion` constant bumps to 2. The client rejects a
`RpcHandshakeAck` whose version differs from its own with a descriptive exception; the server
logs and refuses requests from unversioned/v1 clients. (A v1 client against a v2 server cannot be
given a graceful error it understands — it predates this change; its calls fail at
deserialization rather than misroute.)

- Alternative considered: one global manifest hash. Rejected — fails clients that use a subset of
  server interfaces.
- Alternative considered: warn-only mode / configurable strictness. Deferred — strict fail is the
  roadmap requirement; a `Warn` escape hatch can be added later if rolling-upgrade scenarios
  demand it (noting that *additive* interface changes no longer break dispatch at all, so the
  strict check mainly guards genuinely incompatible skew).

### 5. Session-isolation policy retained, factory consolidated

The value-oriented isolation insight from D2 is kept: every serialize/deserialize of an
invokable payload or response uses a fresh `SerializerSession` from
`RpcSerializationSessionFactory`. What is deleted is the per-argument framing
(`SerializeArgumentsWithIsolatedSession`, the `0xFF` branch of `DeserializeWithIsolatedSession`)
— one session per *message* provides the same isolation once the payload is a single object.
The class is currently duplicated verbatim in `Orleans.Rpc.Client` and `Orleans.Rpc.Server`; it
moves to `Orleans.Rpc.Abstractions/Serialization/` (both projects already reference Abstractions)
with `CreateClientSession`/`CreateServerSession` collapsed into one `CreateSession`.

## Risks / Trade-offs

- **Server can no longer be interface-assembly-agnostic**: deserializing the invokable requires
  the generated codec, i.e. the interface assembly, on the server. → Not a regression: the server
  already needs that assembly for argument/result types and manifest construction.
- **Exception types unknown to the client**: `ExceptionResponse` requires the exception type on
  the receiving side. → Orleans' own fallback (`UnavailableExceptionFallbackException`) handles
  unknown types; grain-thrown framework exceptions (`InvalidOperationException` etc.) are
  universally available.
- **Field-id renumbering on `RpcRequest`** would silently corrupt v1↔v2 traffic. → Mitigated by
  the protocol-version check failing the handshake before any request flows.
- **Telemetry loses `method.id` tags** on the client send path (`SendRequestAsync` sees only the
  request). → Tag method name at the runtime layer (which holds the invokable) instead;
  `method.id` was an ordinal with no stable meaning anyway.
- **Shooter sample runtime behavior**: the sample consumes published `Granville.Rpc.*` packages,
  so it keeps working against old packages and picks the new protocol up on the next package
  bump + rebuild (revision bump per repo convention). Both sides of the sample ship together, so
  the wire break is invisible to it.

## Migration Plan

1. Land protocol + client + server + tests in one change (the wire format is atomic).
2. Bump `GranvilleRevision` and rebuild packages; Shooter and other samples pick up client and
   server together.
3. Rollback = revert the change; no data or persisted state is affected (RPC is transport-only).

## Open Questions

- None blocking. Follow-ups tracked outside this change: migrate the `IAsyncEnumerable` path off
  `MethodId` (currently no external callers), delivery-mode-per-invokable (ROADMAP 1.2 builds
  directly on this change via `invokable.GetMethod()` attribute lookup), and a possible
  `Warn`-mode for contract validation if rolling upgrades need it.
