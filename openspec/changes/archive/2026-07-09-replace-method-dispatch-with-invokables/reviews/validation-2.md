Fix commits: `983527e90`..`69ff55f75` (the round-2 fix pass addressing this review's findings
N1 and N2 — handshake fail-closed ordering fix with e2e test, spec marker-byte carve-out +
tasks.md section 7; dispositions annotated inline below).

Round-1 fix commits: `d73d04297`, `232113d11`, `33adb6866`, `926f3fe41` (the round-1 fix pass whose
dispositions this review verifies). `cc791bd4a` and `5717be75a` interleave chronologically but
are unrelated prompting-plan doc edits, not part of this change. This review itself applied no
source changes (a temporary pre-fix simulation of the hasher was made and reverted; the working
tree is clean).

# Validation review 2: verifying the validation-1 dispositions

Second, independent adversarial pass over `reviews/validation-1.md` (now annotated with
dispositions) and the round-1 fix commits. Scope, per the task:

1. For each original finding, verify the claimed disposition holds — fixed items have a test that
   is genuinely red against pre-fix behavior; rejected items' reasoning holds; deferred items are
   actually tracked.
2. Check the fixes themselves for regressions.
3. One more first-review-quality adversarial pass against `granville/docs/CRITICAL-REVIEW-2026-07.md`
   items D1+D2 and the OpenSpec spec files.

## What was verified (by execution, not just reading)

- **Built** `test/Rpc/Orleans.Rpc.Tests` clean (0 errors) and **ran the full suite: 44/44 green**,
  including the two new end-to-end socket tests (`HandshakeContractRejectionTests`,
  `PreHandshakeRequestRefusalTests`). Also ran `Orleans.Rpc.Security.Tests`: **12/12 green**. This
  independently reproduces the disposition's claimed "44/44 RPC + 12/12 security".
- **Proved findings 1 and 4 red against pre-fix behavior empirically.** I temporarily reverted the
  two behaviors the fix added — inherited-surface flattening (`EnumerateContractMethods`) and data
  schema emission (the `ComputeDataSchemas` append) — while keeping the `ComputeCanonicalContract`
  API so the test project still compiles, then ran the affected classes. Result: **7 of 10 tests
  went red** (both `ContractInheritanceHashTests` base-change cases, and all five
  `ContractDataSchemaHashTests` skew cases — member-type change, id reassignment, nested-DTO change,
  enum renumbering, and the schema-reached-through-generic assertion); the only survivors were the
  three positive-control / purity checks that must pass either way. Restored the file afterward and
  confirmed a clean tree. This is direct evidence the fix, not incidental behavior, makes the tests
  green.
- Re-derived the pre-fix redness of every remaining behavior claim by code reading where a literal
  pre-fix run wasn't meaningful (findings 2, 3, 5 close *missing-test* gaps over paths that already
  existed, so "fails on pre-fix" applies to the fail-closed unit test, not the enforcement tests).
- Traced every fail-closed throw to its propagation site to confirm it actually fails the handshake
  rather than being swallowed.
- Verified finding 7's rejection premise against the in-repo Orleans source directly.

**Bottom line up front:** all seven dispositions hold up — the five "fixed" items have real,
fix-sensitive tests; the deferred item (6) is accurately tracked; the rejected item (7) is
correctly rejected. My independent pass surfaced **two new low-severity issues** (N1, N2 below)
that the fix pass left behind, plus one acknowledged residual worth restating. None of them
falsifies a disposition; N1 is a genuine — if edge-case — regression introduced by the finding-3
server fix.

## Per-finding disposition verification

### Finding 1 — DTO/serializer-schema skew — disposition FIXED — **VERIFIED**

The hasher (`RpcInterfaceContractHasher.ComputeCanonicalContract` /`ComputeDataSchemas`
/`VisitDataType`, `RpcInterfaceContractHasher.cs:37-183`) now emits one canonical line per
`[GenerateSerializer]` type and per enum reachable from the method surface — transitively through
arrays (`HasElementType`), generic arguments, and DTO members, with cycle protection via a shared
`visited` set. DTO lines carry `depth.id:memberType` per inheritance level (base `[Id]` spaces kept
distinct by depth); enum lines carry the full name=value map. `ComputeCanonicalContract` is public
for mismatch diagnostics.

- Determinism across processes (the property the whole feature depends on) holds: schema set is a
  `SortedSet<string>` (Ordinal), per-type member entries are `entries.Sort`ed, enum members are
  `OrderBy`ed — so member/traversal enumeration order cannot perturb the hash. No false-mismatch
  risk for identical assemblies.
- The `ContractDataSchemaHashTests` normalization trick (replace the differing type name with
  `NORM`, then compare canonical contracts) is sound: it isolates the schema contribution from the
  unavoidable type-name difference. The positive control
  (`Identical_Dto_Layout_Yields_Identical_Canonical_Contract`) confirms the schema addition does
  not spuriously differ.
- Red-on-pre-fix: **empirically confirmed** (see above) — with schema emission stripped, all five
  skew tests fail.

**Residual (correctly dispositioned, worth restating):** a `[GenerateSerializer]` type relying on
codegen-implicit ids (`GenerateFieldIds`, no reflectable `[Id]` attributes) produces an empty
`data Type{}` line, so its layout skew is invisible to the hash. The disposition documents this and
the spec requirement is honestly scoped to "`[Id]` number → member type", so it does not overclaim.
See N2 for the one spot where the *other* spec file is not so careful.

### Finding 2 — no e2e test of the handshake rejection path — disposition FIXED — **VERIFIED**

`HandshakeContractRejectionTests` stands up a real LiteNetLib server and a real client over a real
socket. Two interfaces pinned to the same `[GrainInterfaceType("contract.mismatch.probe")]` differ
in `GetValue`'s return type; each host registers exactly one via `PostConfigure`, and because the
probes are deliberately **not** `IGrain`-derived, assembly scanning cannot register both and trip
Orleans' duplicate-pinned-id manifest guard (the blocker recorded in validation-1's "attempted but
abandoned"). The test asserts `StartAsync` throws with an `RpcContractMismatchException` naming the
probe id, found by walking the full exception/`AggregateException` chain — so an unrelated startup
failure would fail the test, not pass it. A positive control (`Matching_Contract_Connects`) proves
the same wiring accepts a match.

- I confirmed the propagation path by reading: `HandleHandshakeAck` (`OutsideRpcClient.cs:431-473`)
  runs `ValidateInterfaceContracts` inside a try, and on any exception calls
  `failedTcs.TrySetException(validationError)` then tears the transport down — so the exception
  really reaches the caller awaiting `handshakeTcs.Task`.
- This test exercises the *enforcement* path (which existed pre-fix), so it is green both before and
  after — exactly as a "missing test" disposition should be. Its passing under a real socket run
  (part of the 44/44) is the confirmation.

### Finding 3 — validation silently no-ops on empty/partial local enumeration — disposition FIXED — **VERIFIED (with a regression note, N1)**

Both fail-open holes are closed:
- **Client:** `GetLocalGrainInterfacesById` (`OutsideRpcClient.cs:532-561`) now throws
  `InvalidOperationException` if it cannot resolve `GrainTypeOptions`/`GrainInterfaceTypeResolver`,
  and delegates per-interface resolution to `RpcContractValidator.BuildLocalInterfaceMap`
  (`RpcContractValidator.cs:33-54`), which **throws** on a resolution failure instead of skipping.
  I traced the throw: it is raised inside `HandleHandshakeAck`'s try (line 445), caught at line 448,
  and fails the handshake — genuinely fail-closed. A legitimately empty registry stays non-fatal
  with an explicit warning, which is the right call (such a client can make no typed calls anyway).
- **Server:** `BuildGrainManifest` (`RpcServer.cs:372-379`) now throws rather than warn-and-omit
  when an interface can't be hashed.
- Unit tests `BuildLocalInterfaceMap_Maps_All_Interfaces` and
  `..._Resolution_Failure_Fails_Closed` (`ContractValidationTests.cs:182-204`) cover the new helper,
  including asserting the inner exception is preserved. Against the pre-fix code the fail-closed test
  would be red because the pre-fix helper swallowed per-interface failures.

The disposition's description of the delivered behavior is accurate. **However**, the server half
introduces a latent ordering inconsistency — see **N1**.

### Finding 4 — DeclaredOnly hides inherited-method changes — disposition FIXED — **VERIFIED**

`EnumerateContractMethods` (`RpcInterfaceContractHasher.cs:64-70`) now flattens declared methods
plus `interfaceType.GetInterfaces()` (which returns the *transitive* interface closure, so
two-level hierarchies are covered — matching `Base_Interface_Method_Change_Changes_Hash_Two_Levels_Down`).
`ContractInheritanceHashTests` uses only `ComputeHash`, so it runs against pre-fix code directly;
**empirically confirmed red** when I reverted to DeclaredOnly (both base-change assertions fail
because the derived interfaces have identical declared surfaces). No double-counting risk: a method
is declared on exactly one interface and `GetInterfaces()` returns distinct types.

### Finding 5 — pre-handshake refusal branch untested — disposition FIXED — **VERIFIED**

`PreHandshakeRequestRefusalTests` connects a raw transport that never handshakes and sends an
`RpcRequest` with a **garbage** `InvokablePayload` (`{0x01,0x02,0x03}`). I confirmed the guard
(`RpcServer.HandleRequest`, `RpcServer.cs:410-425`) fires *before* `connection.ProcessRequestAsync`
(line 430) — i.e., before any payload deserialization — so the garbage payload is never touched;
the server replies `Success=false` with a "Handshake required" message correlated to the request's
`MessageId`. The test asserts exactly those three facts. Runs green over a real socket (part of the
44/44).

### Finding 6 — tasks.md deletion deviations — disposition RECORDED/DEFERRED — **VERIFIED**

Both factual claims re-checked and accurate:
- `RpcGrainReference.InvokeAsyncEnumerableMethodAsync` (`RpcGrainReference.cs:52`) has **zero**
  callers in `src/` or `test/` (grep confirmed).
- The server streaming half still resolves the target via the alphabetical ordinal
  `methods[request.MethodId]` (`RpcConnection.cs:467-472`) — the exact fragility D1 removed
  elsewhere.
- `SerializeResult`'s `0x00` marker logic survives (`RpcConnection.cs:277-324`, marker at line 311)
  and is reachable **only** from the streaming path (`ItemData = SerializeResult(current)`,
  `RpcConnection.cs:552`); the main v2 response path does not use it, and `0xFF` per-argument
  framing is absent from the server/client wire path (grep confirmed).

Tracking is real and specific: `tasks.md` 3.2 carries the deviation note, and **ROADMAP 1.8** is a
concrete, scoped entry ("rework or delete" the streaming path, tied to D1, finding 6). Disposition
holds. (The one gap the tracking left is a spec sentence — see **N2**.)

### Finding 7 — request invokable never disposed / lost pooling — disposition REJECTED — **VERIFIED (rejection is correct)**

The rejection premise ("there is no pooling to lose") is **airtight** against the in-repo source:
- `InvokablePool` (`src/Orleans.Serialization/Invocation/Pools/InvokablePool.cs`) has **zero** call
  sites for `.Get`/`.Return` anywhere in `src/` — the only references are the class definition and
  one historical doc. It is effectively dead code; nothing rents or returns request invokables.
- The proxy generator creates the request via `new T()` for the common empty-constructable case
  (`ProxyGenerator.cs:133-138`); the activator-based `GetInvokable<T>()` fallback is used only for
  non-empty-constructable/activator invokables and still routes to no pool.
- The generated `Dispose()` (`InvokableGenerator.GenerateDisposeMethod`, `InvokableGenerator.cs:492-521`)
  only assigns each instance field to `default` and calls `base.Dispose()` — it never calls
  `InvokablePool.Return`. So even if a request were pool-rented, disposing would not return it.
- Upstream's own client path `OutgoingCallInvoker` (`src/Orleans.Core/Runtime/OutgoingCallInvoker.cs`)
  has **zero** `Dispose` calls — it never disposes the request either. Granville matches upstream.
- The asymmetry the reviewer noted is real but correct: the client *does* dispose the `Response`
  (`RpcGrainReferenceRuntime.cs:56,76,101`), because `Response`/`ResponsePool` is genuinely pooled;
  requests are not.

Adding `request.Dispose()` would null fields on an about-to-be-GC'd object and save no allocation.
Rejection stands.

## Regression check of the fixes

- **Cross-process hash determinism** (the load-bearing invariant): preserved — all ordering is
  canonicalized (SortedSet + sorted entries + OrderBy on enum members). The hash *value* changed
  from pre-fix, but it changes identically on both peers, so matched deployments still match. A
  version-skewed peer running the old hasher would mismatch — but that is also a protocol-version
  mismatch (v2), which fails first. No false-reject regression.
- **Backing-field / property-target `[Id]` handling**: each id is captured exactly once
  (auto-property backing fields carry no `[Id]` unless field-targeted; the `member switch` handles
  both `FieldInfo` and `PropertyInfo`). No double counting.
- **Client fail-closed throw**: correctly caught and converted to a handshake failure, not an
  unobserved exception (traced above).
- **The full RPC + security suites pass** post-fix (44/44 + 12/12) — no existing test regressed.

One genuine regression and one doc inconsistency, both introduced/left by the fix pass:

> **Round-2 fix pass 2026-07-08 (Fable 5, fresh session):** both findings independently
> verified before any change (N1 reproduced red with a new e2e test), then FIXED —
> dispositions annotated inline below. Full suites after fixes: 45/45 RPC + 12/12 security.

### N1 (LOW, new) — Server marks the connection handshake-complete *before* the now-throwable manifest build, weakening the very guard finding 3/5 rely on

> **Disposition (round-2 fix pass, 2026-07-08): FIXED.** Independently verified by code
> reading, then reproduced empirically with a new e2e test before changing anything:
> `FailedHandshakeAdmissionTests.Request_After_Failed_Handshake_Is_Still_Refused`
> (`HandshakeEnforcementTests.cs`) mutates the server's `GrainTypeOptions` *after* startup to
> add an un-hashable entry (`BuildGrainManifest` re-reads the options at handshake time;
> startup consumed them already), sends a valid current-version handshake over a real socket
> (manifest build throws, no ack), then sends a request on the same connection. **Red
> pre-fix for exactly the predicted reason:** the request was admitted past the guard and
> reached `RpcConnection.DeserializeInvokable` (server log shows the garbage-payload
> deserialization error), instead of the "Handshake required" refusal. Fix applied in
> `RpcServer.HandleHandshake`: `BuildGrainManifest()` now runs *before* the connection is
> marked handshake-complete, and the catch block additionally removes the
> `_completedHandshakes` entry so any mid-handshake failure (including a failed ack send)
> leaves the connection refused. Test green post-fix; full suites 45/45 RPC + 12/12 security.
> Tracked as tasks.md 7.1.
> (Test-authoring note for future reviewers: an earlier draft of this test passed spuriously
> pre-fix because its grain key contained the substring "handshake", which the admitted
> request's deserialization error echoes back — the assertion now requires the guard's
> literal "Handshake required" message.)

`HandleHandshake` sets `_completedHandshakes[connectionKey] = handshake.ProtocolVersion`
(`RpcServer.cs:226`) **before** calling `BuildGrainManifest()` (`RpcServer.cs:230`). Finding 3's
server fix made `BuildGrainManifest` throw on an un-hashable interface. When it throws, the catch at
`RpcServer.cs:318` logs and rethrows without sending an ack — but the connection is **already**
marked handshake-complete. The pre-handshake guard (`RpcServer.cs:410`) keys off that same
dictionary, so any request arriving on that connection afterward would now be **admitted** rather
than refused, and the `_completedHandshakes` entry leaks for a connection that received no manifest.

- **Why it's LOW, not HIGH:** a conforming client never receives the ack, so it never sends
  requests; and the throw only fires for the rare case of an interface that genuinely cannot be
  hashed. So it is not reachable through the normal client. But it is a real inconsistency the
  "fail closed" change created: on manifest-build failure the server leaves itself in a state that
  is *more* permissive, not less.
- **Suggested fix:** on manifest-build failure, remove the key
  (`_completedHandshakes.TryRemove(connectionKey, out _)`), or move the
  `_completedHandshakes[connectionKey] = ...` assignment to *after* a successful manifest build and
  ack send. Either restores the fail-closed intent end-to-end.

### N2 (LOW, new) — The `rpc-method-dispatch` spec states the `0x00` marker byte is gone unconditionally, but the retained streaming path still emits it

> **Disposition (round-2 fix pass, 2026-07-08): FIXED.** Verified: the requirement sentence
> at `specs/rpc-method-dispatch/spec.md` was unqualified while `RpcConnection.SerializeResult`
> still emits the `0x00` marker on the streaming path. The requirement is now scoped to the
> request/response dispatch path with the dormant `IAsyncEnumerable` streaming path carved
> out explicitly (referencing ROADMAP 1.8 and validation-1 finding 6), matching the honesty
> already applied to tasks.md 3.2. `openspec validate replace-method-dispatch-with-invokables
> --strict` passes. Tracked as tasks.md 7.2.

`specs/rpc-method-dispatch/spec.md:84-85` (Requirement, unqualified): "The custom per-argument
`0xFF` framing format and the `0x00` result marker byte **SHALL NOT be used**." Finding 6 itself
confirms the `0x00` marker survives in `SerializeResult` on the out-of-scope `IAsyncEnumerable`
streaming path. The fix pass annotated `tasks.md` 3.2 and added ROADMAP 1.8 for exactly this
deviation, but did **not** carve it out of the spec delta, so the spec now overstates what shipped.

- The accompanying scenario (`spec.md:93-97`) is scoped to "any v2 request or response payload,"
  which the streaming `ItemData` arguably is not, so the *scenario* is defensible; it is the
  absolute *requirement* sentence that is contradicted.
- **Suggested fix:** add "(the legacy streaming path retains it until ROADMAP 1.8)" to the
  requirement, matching the honesty already applied to `tasks.md` 3.2.

## Independent adversarial pass — D1, D2, and the spec files (as a first review)

- **D1 (dispatch via serialized invokables).** Spec `rpc-method-dispatch` faithfully encodes D1:
  requests carry only the serialized invokable (no ordinal `MethodId`, no re-serialized args, no
  `ReturnTypeName`); the server binds via `SetTarget` and `await Invoke()`; no assembly scan / hash
  fallback exists on the call path. validation-1's own positive result (generic methods and
  overloads round-trip; the deleted symbols have zero references) plus the 44/44 run corroborate
  this. The **one** place D1's promise ("no ordinal dispatch") is not yet universal is the streaming
  path (finding 6 / N2 / ROADMAP 1.8) — correctly out of scope but not yet spec-honest.
- **D2 (wire framing / isolated sessions).** Spec requires one fresh `SerializerSession` per message
  and forbids the `0xFF`/`0x00` framing. Confirmed the `0xFF` per-argument framing is gone from the
  server/client path; the `0x00` marker persists only in the streaming `SerializeResult` (N2). The
  session-isolation policy (`RpcSerializationSessionFactory`, consolidated into Abstractions) is
  intact per validation-1's "verified clean". No new issue beyond N2.
- **Spec files generally.** `rpc-contract-validation/spec.md` was correctly extended with the
  inherited-surface + data-schema coverage and the fail-closed requirement and scenarios; its
  "`[Id]` number → member type" scoping honestly matches the implementation's residual limitation.
  `rpc-method-dispatch/spec.md` is accurate except for N2.

## Verdict

**All seven validation-1 dispositions hold up.** Findings 1–5 are backed by tests that are
genuinely sensitive to the fixes (1 and 4 proven red against pre-fix behavior by a controlled
revert; 2/3/5 exercise the real paths and pass under socket-level runs); finding 6 is accurately
recorded and concretely tracked (tasks.md 3.2 + ROADMAP 1.8); finding 7 is correctly rejected
against the actual Orleans source. The full suites pass (44/44 RPC + 12/12 security), reproduced
here by execution.

The fix pass left **two new low-severity items**: N1 (a real, if edge-case, regression in which the
server's handshake-complete flag is set before the now-throwable manifest build, weakening the
pre-handshake guard on failure) and N2 (the `rpc-method-dispatch` spec overstates that the `0x00`
marker byte is gone). Neither undermines the dispositions; N1 is worth fixing before this ships, N2
is a one-line spec honesty correction.
