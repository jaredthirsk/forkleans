Fix commits: `d73d04297`, `232113d11`, `33adb6866`, `926f3fe41` (round-1 fix pass — added
adversarial tests from this review, hardened contract validation, added handshake
rejection tests, recorded dispositions below). Note: `cc791bd4a` and `5717be75a` land
chronologically between these but are unrelated prompting-plan doc edits, not part of
this change — added retroactively since the fix session predated the
"prepend a Fix commits line" convention.

# Adversarial review: replace-method-dispatch-with-invokables

Reviewed against `granville/docs/CRITICAL-REVIEW-2026-07.md` item D1 (+D2) and the OpenSpec
change `openspec/changes/replace-method-dispatch-with-invokables/` (proposal.md, design.md,
tasks.md, both spec.md files). Commits reviewed: `22267a8c5`..`dedcd9788` (protocol v2 through
docs). No fixes applied — findings only.

## What was verified

- Built the RPC stack (`test/Rpc/Orleans.Rpc.Tests`, `Orleans.Rpc.Security.Tests`) and ran the
  existing suite: 24/24 + 12/12 green.
- Wrote 5 new adversarial tests (`test/Rpc/Orleans.Rpc.Tests/AdversarialDispatchTests.cs` +
  supporting grains/interfaces) covering: numeric overloads (`int`/`long`/`double`/`object`,
  no widening), generic collection arguments (`List<int>`, `Dictionary<,>`, `List<DTO>`), a
  closed generic grain interface (`IEchoGrain<string>`), a **generic method**
  (`Reflect<T>(T)`), and client/server contract-hash key alignment (including a genuine
  mismatch rejection and a non-no-op check). All 5 pass — final suite: 29/29 RPC + 12/12
  security.
- Confirmed no upstream Orleans files were touched by the change (`git diff --name-only` across
  the 5 commits stays within `src/Rpc/`, `test/Rpc/`, `openspec/`, `granville/`).
- Confirmed all deletions promised by `tasks.md` (`InvokeGrainMethodAsync`,
  `ResolveInterfaceAndMethodAsync`, `DeserializeArguments`, `CreateOrleansMessage`,
  `IsTaskWithResult`, `MethodRequest`, `GetMethodId`, `GetMethodArguments`, ordinal
  `InvokeRpcMethodAsync` overloads) have zero remaining references in `src/Rpc/`.
- Positive/surprising result: generic **methods** work over the wire. Orleans codegen emits a
  generic invokable (`Invokable_..._1<T>`); the closed instantiation survives isolated-session
  (de)serialization across the independent client/server runtimes and dispatches correctly.

New test files (untracked, left in place):
- `test/Rpc/Orleans.Rpc.TestGrainInterfaces/IAdversarialDispatchGrain.cs`
- `test/Rpc/Orleans.Rpc.TestGrainInterfaces/IGenericMethodProbe.cs`
- `test/Rpc/Orleans.Rpc.TestGrains/AdversarialDispatchGrains.cs`
- `test/Rpc/Orleans.Rpc.Tests/AdversarialDispatchTests.cs`

Attempted but abandoned: a true socket-level cross-assembly contract-mismatch test (client and
server built from genuinely different contract-assembly versions of the same interface,
connected over a real handshake). Blocked by Orleans' own manifest builder, which throws at
server startup when two assemblies register the same pinned `[GrainInterfaceType]` id in one
process (`SiloManifestProvider.CreateInterfaceManifest`, `src/Orleans.Runtime/Manifest/
SiloManifestProvider.cs:52`) — this is an Orleans safety net, not a product bug, but it means the
handshake-rejection path currently has **no** end-to-end test (see Finding 2).

## Findings (ranked by severity)

> **Fix pass 2026-07-08 (Fable 5, fresh session):** every finding was independently verified
> before any change; dispositions are annotated inline under each finding below. Summary:
> findings 1–5 fixed (with tests), 6 recorded/deferred to ROADMAP 1.8, 7 rejected (premise
> factually wrong). Full suite after fixes: 44/44 RPC + 12/12 security.

### 1. MEDIUM — Contract validation is blind to DTO/serializer-schema skew (the most common "different version" case)

> **Disposition: FIXED.** Verified by code reading (hash covered method signatures only).
> `RpcInterfaceContractHasher` now emits, in addition to the method surface, one canonical
> schema line per `[GenerateSerializer]` type and per enum reachable from the signatures —
> transitively through generic arguments, arrays, and DTO members — capturing `[Id]` number →
> member type per inheritance level, and enum name=value maps. Tests:
> `ContractDataSchemaHashTests` (member-type change, id reassignment, nested-DTO change,
> enum renumbering each change the contract; identical layouts hash identically — proven via
> type-name normalization of the new public `ComputeCanonicalContract`). Residual limitation,
> documented deliberately: types relying on codegen-implicit field ids
> (`GenerateFieldIds`) carry no reflectable `[Id]` attributes, so their layout remains
> invisible to the hash; explicit `[Id]` annotation (the dominant and recommended pattern,
> used by all Granville RPC protocol types and samples) is fully covered.

`RpcInterfaceContractHasher.ComputeHash` (`src/Rpc/Orleans.Rpc.Abstractions/Protocol/
RpcInterfaceContractHasher.cs:38-71`) hashes only method **signatures** — return type name,
method name, generic arity, parameter type names. It never incorporates the
`[GenerateSerializer]` field layout (`[Id(n)]` assignments) of the argument/return DTOs.

**Failure scenario:** client and server reference different versions of a grain-interface
assembly where a DTO argument type changed (a field's `[Id]` reused for a different type, a
field removed, a field's declared type changed) but no grain-interface method signature
changed. The contract hash is identical on both sides, the handshake passes, and the failure
only surfaces later as a runtime deserialization error or (worse) a silently-wrong value if the
old and new field layouts happen to decode compatibly. This is exactly the "client/server built
from different versions of a contract assembly" scenario the task explicitly asked to probe,
and it is the realistic versioning-skew case in practice — DTO changes are far more common than
raw method-signature changes. The proposal's language ("fails loudly at handshake instead of
misrouting") oversells the protection actually delivered for this case.

### 2. MEDIUM — No end-to-end test of the handshake rejection path

> **Disposition: FIXED.** Verified: no prior test drove the real socket path.
> `HandshakeContractRejectionTests` now runs a real LiteNetLib server and a real client whose
> `GrainTypeOptions` registers a differently-shaped interface pinned to the same
> `[GrainInterfaceType]` id as the server's variant (each host opts into exactly one variant
> via `PostConfigure`, sidestepping the duplicate-pinned-id manifest guard that blocked the
> original attempt — the probe interfaces are deliberately not `IGrain`-derived so assembly
> scanning cannot register both on both sides). The client's `StartAsync` fails with an
> `RpcContractMismatchException` naming the probe id — exercising `HandleHandshakeAck`,
> the handshake completion source, teardown, and propagation through `ConnectToServerAsync`
> over a real handshake. A positive control (same variant both sides) connects.

Every contract/version test in the suite (`ContractValidationTests.cs`) is unit-level — feeding
hand-built dictionaries straight into `RpcContractValidator.ValidateInterfaceContracts` /
`ValidateProtocolVersion`. The actual production path — `OutsideRpcClient.HandleHandshakeAck`
(`src/Rpc/Orleans.Rpc.Client/OutsideRpcClient.cs:431-473`) computing local hashes, calling the
validator, tearing down the connection on failure, and propagating the exception back through
`ConnectToServerAsync`'s awaited `handshakeTcs.Task` (`OutsideRpcClient.cs:307-320`) — is never
exercised over a real socket in either the pre-existing suite or my additions.

I verified the wiring by inspection (client `RpcConnection` sets `e.ConnectionId = ServerId`, so
the handshake-ack lookup key matches the key `ConnectToServerAsync` registered in
`_handshakeCompletions`, so a validation exception really does reach the awaiting caller) and
confirmed via a unit test that the key the server publishes and the key the client computes
agree (`Server_Published_Contract_Hash_Keys_Align_With_Client_Local_Keys` in the new test file).
But there is no test that starts a real mismatched client against a real server and asserts the
connection attempt throws `RpcContractMismatchException`.

Note: the natural way to build that test — two assemblies both declaring an interface pinned to
the same `[GrainInterfaceType]` id, one used by the server and a different-signature one used
only by the client — is blocked by Orleans' own duplicate-pinned-id guard at manifest-build time
(see "Attempted but abandoned" above), so this gap is not trivial to close in-process. Options:
a version that connects a server AND client with the *server's* assembly only, and separately
unit-tests that a doctored `RpcHandshakeAck.GrainManifest.InterfaceContractHashes` entry
(simulating what a divergent server would send) causes the real client's `HandleHandshakeAck`
to close the connection — this exercises the real code path without needing two colliding
pinned ids in one process.

### 3. MEDIUM — Validation silently becomes a no-op if local interface enumeration is empty or partial

> **Disposition: FIXED.** Verified by code reading (both catch blocks reduced failures to
> warnings; the validator treats "no shared interfaces" as success). Contract validation now
> fails closed on both sides: `OutsideRpcClient.GetLocalGrainInterfacesById` propagates
> enumeration failures (failing the handshake through the same path finding 2's e2e test
> exercises), per-interface id-resolution moved to a new testable
> `RpcContractValidator.BuildLocalInterfaceMap` that throws instead of skipping (unit tests
> added), and `RpcServer.BuildGrainManifest` refuses to publish a partial hash manifest
> instead of warning-and-omitting. A genuinely empty local interface registry (a client with
> no grain interfaces registered) remains non-fatal — such a client cannot make typed calls
> anyway — but now logs an explicit "validation skipped" warning. Spec delta updated with the
> fail-closed requirement and scenario.

`OutsideRpcClient.GetLocalGrainInterfacesById` (`OutsideRpcClient.cs:529-554`) swallows any
exception per-interface and simply omits that interface from the result; if the whole lookup
fails (e.g. `IOptions<GrainTypeOptions>` not yet configured) it logs a warning and returns an
empty dictionary. `RpcContractValidator.ValidateInterfaceContracts` treats "no shared
interfaces" as unconditional success (`RpcContractValidator.cs:37` early-return, and the
per-entry loop at `:40-49` simply skips anything not in the local map).

**Failure scenario:** any client configuration bug that leaves `GrainTypeOptions.Interfaces`
empty or missing an entry at handshake time gets **zero contract protection** for those
interfaces, with only a warning-level log (easy to miss) and no distinguishable failure mode
from "everything matched". My new test confirms the map is populated correctly in the standard
`UseOrleansRpcClient` setup, but there is no fail-safe or elevated-severity signal for the case
where it isn't.

### 4. LOW — Contract hash is `DeclaredOnly`; inherited-method changes are invisible

> **Disposition: FIXED.** Reproduced first: `ContractInheritanceHashTests` (one- and
> two-level inheritance, identical derived surfaces over diverged bases) failed red against
> the pre-fix hasher. The hasher now flattens the full method surface — declared plus every
> method inherited via `Type.GetInterfaces()` — so a base-contract change alters every
> derived hash regardless of whether the base is independently registered. Tests green
> post-fix; spec delta scenario added.

`RpcInterfaceContractHasher.ComputeHash` uses
`BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly`
(`RpcInterfaceContractHasher.cs:29`). A breaking change to a method inherited from a base grain
interface does not change the derived interface's own hash. This is caught only if the base
interface is itself independently present in `GrainTypeOptions.Interfaces` and separately
validated — a non-grain base interface, or a base interface only one side happens to register,
escapes detection entirely. No test in the suite (existing or new) covers a multi-level grain
interface inheritance hierarchy.

### 5. LOW — Server's "refuse pre-handshake request" branch is untested

> **Disposition: FIXED.** `PreHandshakeRequestRefusalTests` connects a raw LiteNetLib
> transport (no `RpcHandshake` ever sent) to a real server and sends a serialized
> `RpcRequest`; the server's guard responds with `Success = false` and a "handshake required"
> message correlated to the request's `MessageId` — no dispatch, no hang.

`RpcServer.HandleRequest` refuses requests on connections that have not completed a
current-version handshake (`src/Rpc/Orleans.Rpc.Server/RpcServer.cs:404-420`, corresponding to
tasks.md 3.3's "refuse requests on connections without a completed v2 handshake"). No test in
the suite sends a request before, or without, a handshake to confirm this branch actually fires
and returns the expected `Success = false` response instead of e.g. throwing or hanging.

### 6. LOW — Deviations from tasks.md's stated deletions

> **Disposition: RECORDED / DEFERRED.** Both observations verified accurate; both are
> out of scope per the proposal ("the `IAsyncEnumerable` streaming path … is tracked as
> follow-up work"). The deviation is now documented in `tasks.md` 3.2, and the orphaned
> streaming path — dead client entry point, live ordinal-dispatch fragility on the server
> half, and the surviving `0x00` marker-byte logic in `SerializeResult` — is tracked as
> **ROADMAP item 1.8** (rework onto invokable-carried method identity, or delete until
> streaming is designed properly). No code changed here by design.

- `RpcConnection.SerializeResult`'s `0x00` marker-byte logic still exists in full
  (`src/Rpc/Orleans.Rpc.Server/RpcConnection.cs:277-324`), though tasks.md 3.2 said to delete
  "`SerializeResult`'s marker-byte logic". It is only reachable from the out-of-scope
  `IAsyncEnumerable` streaming path today, so this is defensible, but it is an undocumented
  deviation from the task list as written.
- The `IAsyncEnumerable` streaming path is now orphaned and internally inconsistent:
  `RpcGrainReference.InvokeAsyncEnumerableMethodAsync(int methodId, object[] arguments, ...)`
  (`src/Rpc/Orleans.Rpc.Client/RpcGrainReference.cs:52`) has zero callers anywhere in `src/` or
  `test/` (confirmed by grep), yet the server still resolves the target method via the
  alphabetical-ordinal table `methods[request.MethodId]`
  (`src/Rpc/Orleans.Rpc.Server/RpcConnection.cs:462-472`) — precisely the fragility D1 eliminated
  everywhere else. This predates the change (the pre-change client never wired it either) and is
  explicitly out of scope per the proposal, but the feature is effectively dead code with the
  original bug still live inside it.

### 7. LOW (perf, not correctness) — Request invokable is never disposed on the client, losing Orleans' invokable pooling

> **Disposition: REJECTED — the premise is factually wrong; there is no pooling to lose.**
> Independently verified against the in-repo Orleans source: (a) `InvokablePool`
> (`src/Orleans.Serialization/Invocation/Pools/InvokablePool.cs`) has **zero** usages
> anywhere in `src/` — nothing rents request invokables from a pool; (b) the code generator
> (`ProxyGenerator`/`InvokableGenerator`) emits proxies that `new` each invokable and a
> `Dispose()` that only nulls instance fields — it returns nothing to any pool; (c) upstream's
> own client path (`GrainReferenceRuntime.InvokeMethodAsync`, `OutgoingCallInvoker`) never
> calls `request.Dispose()` either. Granville's behavior therefore matches upstream exactly,
> and adding a per-call `Dispose()` would only null fields on an object that is immediately
> garbage — no allocation is avoided. If a future Orleans version introduces client-side
> request pooling, we inherit that decision at the next upstream sync. The asymmetry the
> reviewer noted (server disposes `Response`) is upstream's asymmetry too: `Response`
> objects *are* pooled (`ResponsePool` has real users); requests are not.

`RpcGrainReferenceRuntime.InvokeMethodAsync<T>` / `InvokeMethodAsync` / `InvokeMethod`
(`src/Rpc/Orleans.Rpc.Client/Runtime/RpcGrainReferenceRuntime.cs:41-95`) serialize the generated
`request` invokable but never call `request.Dispose()`, so it is never returned to Orleans'
invokable object pool the way upstream's `OutgoingCallInvoker` path does. This is allocation
churn on every single RPC call — mildly at odds with the library's stated sub-10ms-latency goal.
Asymmetric with the server side, which does dispose the `Response` object
(`RpcConnection.cs:160-165`).

## Out of scope, noted for completeness

Concurrent requests to the same grain id dispatch with no turn-based gate onto a single
`SimpleRpcGrainContext` instance — this is D5 (actor semantics), explicitly out of scope for
this change, not a defect introduced here.

## Verified clean

- No upstream Orleans files touched by any of the 5 commits.
- All promised deletions in tasks.md sections 1-3 confirmed absent from `src/Rpc/` (zero
  grep hits for `InvokeGrainMethodAsync`, `ResolveInterfaceAndMethodAsync`,
  `DeserializeArguments`, `CreateOrleansMessage`, `IsTaskWithResult`, `MethodRequest`,
  `GetMethodId`, `GetMethodArguments`).
- `RpcSerializationSessionFactory` consolidated into `Orleans.Rpc.Abstractions` as designed; no
  duplicate copies remain in Client/Server.
