# Tasks: replace-method-dispatch-with-invokables

All work is under `/src/Rpc/` and `/test/Rpc/` — verify at the end that no upstream Orleans file
changed (nothing to add to `MODIFICATIONS-TO-UPSTREAM.md`).

## 1. Protocol & shared infrastructure (Orleans.Rpc.Abstractions)

- [x] 1.1 `RpcRequest`: add `byte[] InvokablePayload`; remove `MethodId`, `Arguments`,
      `ReturnTypeName`; keep `GrainId`, `InterfaceType`, `TimeoutMs`, `TargetZoneId`; renumber
      `[Id]`s. Bump the protocol version constant to 2 (`RpcHandshake`/`RpcHandshakeAck` defaults).
- [x] 1.2 `RpcGrainManifest`: add `Dictionary<string, string> InterfaceContractHashes`.
- [x] 1.3 New `RpcInterfaceContractHasher` (static): canonical signature strings from a CLR
      interface type, ordinal sort, SHA-256 hex. New `RpcContractMismatchException` with the list
      of (interface, localHash, remoteHash).
- [x] 1.4 Move `RpcSerializationSessionFactory` into `Orleans.Rpc.Abstractions/Serialization/`
      (single `CreateSession()`); delete the `0xFF` framing serialize method and the `0xFF`/`0x00`
      marker branches; delete the duplicate client/server copies and fix DI registrations.

## 2. Client (Orleans.Rpc.Client)

- [x] 2.1 `RpcGrainReferenceRuntime`: serialize the invokable (isolated session) into
      `RpcRequest`, populate `TimeoutMs` from `GetDefaultResponseTimeout()` when present and
      `TargetZoneId` from `RpcGrainReference.ZoneId`; send via `OutsideRpcClient.SendRequestAsync`;
      deserialize the Orleans `Response` — return typed result or rethrow the contained exception.
      Applies to all three entry points (`InvokeMethodAsync<T>`, void, one-way `InvokeMethod`).
- [x] 2.2 Delete `GetMethodId` (assembly scan + hash fallback) and `GetMethodArguments`
      (reflection workaround) from `RpcGrainReferenceRuntime`.
- [x] 2.3 Delete `RpcGrainReference.InvokeRpcMethodAsync(int methodId, …)` overloads and both
      `OutsideRpcClient.InvokeRpcMethodAsync<T>(…, int methodId, object[] args)` overloads
      (including the Shooter convention-based grain-type fallback inside the latter). Leave the
      `IAsyncEnumerable` path untouched (out of scope).
- [x] 2.4 `OutsideRpcClient.SendRequestAsync`: replace `method.id` telemetry tags (method name is
      tagged at the runtime layer where the invokable is available).
- [x] 2.5 `HandleHandshakeAck`: validate protocol version == 2, then compare
      `InterfaceContractHashes` against locally computed hashes for resolvable interfaces; on
      mismatch throw `RpcContractMismatchException` and fail the connection (surface through the
      connect/manifest-ready path).

## 3. Server (Orleans.Rpc.Server)

- [x] 3.1 `RpcConnection.ProcessRequestAsync`: deserialize `InvokablePayload` to `IInvokable`
      (isolated session; on failure send a transport-level error naming grain + interface);
      authorize via `invokable.GetMethod()`/`GetInterfaceType()`; get activation;
      `SetTarget(grainContext)`; `var response = await invokable.Invoke()`; serialize the
      `Response` (isolated session, no marker byte) into `RpcResponse.Payload`.
- [x] 3.2 Delete `InvokeGrainMethodAsync`, `ResolveInterfaceAndMethodAsync`,
      `DeserializeArguments`, `SerializeResult`'s marker-byte logic, `IsTaskWithResult`,
      `CreateOrleansMessage`, and `MethodRequest.cs`.
      *Deviation (validation-1 finding 6): `SerializeResult`'s `0x00` marker-byte logic was
      retained — it is reachable only from the out-of-scope `IAsyncEnumerable` streaming path,
      which still uses ordinal method-id dispatch and has no callers. Tracked as ROADMAP 1.8.*
- [x] 3.3 `RpcServer.BuildGrainManifest`: populate `InterfaceContractHashes` via
      `RpcInterfaceContractHasher`; refuse requests on connections without a completed v2
      handshake.
- [x] 3.4 `RpcAuthorizationContext` (Orleans.Rpc.Security): remove `MethodId`; confirm no filter
      depends on it (filters use `Method`/`GrainInterface`).

## 4. Tests (test/Rpc/) — the suite is the contract

- [x] 4.1 Extend `Orleans.Rpc.TestGrainInterfaces`/`TestGrains` with: overloaded methods
      (`Do(int)` / `Do(string)`), a void `Task` method, a method throwing a typed exception, and
      methods whose alphabetical order differs from declaration order.
- [x] 4.2 Dispatch correctness (extend `Orleans.Rpc.Tests`): existing greeting/echo/complex-type
      tests pass unchanged; overload calls hit the correct overload; void method completes; typed
      exception surfaces with original type and message.
- [x] 4.3 Contract hasher unit tests: identical type → identical hash; insertion, rename,
      parameter change, return-type change each change the hash; hash independent of member
      enumeration order.
- [x] 4.4 Contract-mismatch rejection: handshake-ack validation with a doctored
      `InterfaceContractHashes` entry throws `RpcContractMismatchException` naming the interface;
      server-only interfaces are ignored; version != 2 in the ack is rejected.
- [x] 4.5 Regression test (interface-insertion misroute): craft the invokable for method M,
      serialize/deserialize it, and assert it executes M on a grain whose interface contains an
      alphabetically-earlier added method — i.e. dispatch is invariant to method-ordinal shifts.
      Plus a wire-level test that `RpcRequest` no longer contains a method ordinal.
- [x] 4.6 Session isolation regression: two consecutive calls sharing a repeated string argument
      both deserialize correctly (fresh-session-per-message).

## 5. Verification & docs

- [x] 5.1 Build `Granville.Rpc.sln`/RPC projects and run the full `test/Rpc/` suite
      (`Orleans.Rpc.Tests`, `Orleans.Rpc.Security.Tests`); all green.
- [x] 5.2 `git diff --stat` confirms no changes outside `/src/Rpc/`, `/test/Rpc/`, `/openspec/`;
      no `MODIFICATIONS-TO-UPSTREAM.md` update needed.
- [x] 5.3 Refresh `/src/Rpc/docs/` protocol/serialization pages that describe `MethodId`,
      argument framing, or marker bytes; note the v1→v2 wire break and the handshake contract
      check.
- [x] 5.4 Commit in logical chunks (protocol, client, server, tests, docs) with conventional
      messages.

## 6. Post-review hardening (validation-1 fix pass)

Dispositions for every adversarial-review finding are annotated in
`reviews/validation-1.md`.

- [x] 6.1 Contract hash covers the full inherited method surface (finding 4) and the
      `[GenerateSerializer]`/`[Id]` layout plus enum maps of all reachable data types
      (finding 1); `ComputeCanonicalContract` exposed for mismatch diagnostics; hasher tests
      extended (`ContractSchemaHashTests.cs`).
- [x] 6.2 Fail-closed contract validation (finding 3): client handshake fails on local
      interface enumeration/resolution failure (`RpcContractValidator.BuildLocalInterfaceMap`),
      server refuses to publish a partial hash manifest; unit tests added.
- [x] 6.3 End-to-end handshake rejection test over a real socket (finding 2) and
      pre-handshake request refusal test (finding 5) (`HandshakeEnforcementTests.cs`).
- [x] 6.4 Record deviations (finding 6): tasks.md 3.2 annotated; orphaned `IAsyncEnumerable`
      path tracked as ROADMAP 1.8. Finding 7 rejected with evidence (no request pooling
      exists to lose; upstream does not dispose client-side requests either).
- [x] 6.5 Spec delta (`rpc-contract-validation`) updated: inherited-surface + data-schema
      hash coverage, fail-closed validation requirement and scenarios.

## 7. Post-review hardening (validation-2 fix pass)

Dispositions for the round-2 findings are annotated in `reviews/validation-2.md`.

- [x] 7.1 Fail-closed handshake ordering (validation-2 N1): the server marks a connection
      handshake-complete only after the manifest build succeeds, and unmarks it if handshake
      processing fails for any reason (including a failed ack send). E2E test
      `FailedHandshakeAdmissionTests` proves a request sent after a failed handshake is
      refused by the pre-handshake guard (red pre-fix: the request was admitted and reached
      payload deserialization).
- [x] 7.2 Spec honesty (validation-2 N2): `rpc-method-dispatch` marker-byte requirement scoped
      to the request/response dispatch path, with the retained streaming-path `0x00` marker
      carved out explicitly (ROADMAP 1.8, validation-1 finding 6).
