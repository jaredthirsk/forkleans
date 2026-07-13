# WP5.2 Stage 2 — skeptical maintainer red-team read

**Review date:** 2026-07-13
**Verdict:** **Not ready to post.** I would decline to discuss the proposed API shape until the
request is reduced, its compatibility contract is made concrete, and the motivating implementation
and its maintenance evidence are publicly inspectable.

## Review standard

This is a first-read review from the point of view of a dotnet/orleans maintainer, not a review of
whether Granville can make this work in its own repository. A type being public does not make it an
SPI, and a local workaround being successful does not establish that Orleans should carry its
compatibility cost.

For the factual-grounding portion, **“supported” means the statement is actually established by
`FORK-EXIT-SPIKE.md` or `CRITICAL-REVIEW-2026-07.md`, as this stage asks**. A statement marked
“not traceable” may still be true in current source; it is not adequately evidenced by the two
named documents and should not be made in the issue without a public, immutable source/test link.

## First objection — this is not yet a small, bounded API request

The title and opening call this “a small supported extensibility surface,” but the requested
commitment is much broader:

- The first three table rows ask Orleans to support the interaction of at least fifteen existing
  types, generated code, serialization behavior, protected construction, metadata options, and
  keyed-DI composition. Saying “document this combination” does not reduce that to a small surface:
  it is a request to promise that all of those implementation-adjacent pieces continue to compose
  in a particular way.
- The two purportedly missing pieces are not cosmetic helpers. A generated-proxy factory commits
  Orleans to an activation model for generated types. A public ambient-context write scope commits
  it to a new authority boundary in the runtime. Both are architectural decisions whose semantics
  will constrain code generation and scheduling work later.
- The request uses intentionally noncommittal wording where a maintainer needs a decision:
  “bless,” “document,” “support,” “advanced SPI,” “compatibility test,” and “same policy as other
  public infrastructure APIs” are never defined. Which assembly owns each contract? Is it
  supported only for generated proxies, or for arbitrary `GrainReference` subclasses? What is the
  trimming/AOT promise? Does compatibility mean source, binary, wire, or behavioral compatibility?
  Which changes are allowed within a major release? The draft answers none of those.

The document asks maintainers to infer the intended contract from Granville's current
implementation. That is precisely the inverse of the normal public-API bar: an upstream API needs
a narrow contract independent of one consumer's implementation.

The fork-exit spike actually gives a reason to be more cautious here. It concludes that, after
restructuring, `GrainReference`, `GrainReferenceShared`, `GrainReferenceActivator`,
`IGrainReferenceActivatorProvider`, `IGrainReferenceRuntime`, the resolver/manifest SPI, and the
serializer SPI are public building blocks, while `RuntimeContext` is the one irreducible internal
ask (spike §5, especially lines 142–151 and 175–177). That does **not** establish that all of those
public building blocks should become a jointly supported external runtime contract. It establishes
only that Granville can currently compose them.

### What I would ask before considering it

1. Split the proposal into independently acceptable asks. The ambient-context primitive and proxy
   construction helper should not be smuggled in with a broad request to “bless” public types.
2. For every requested guarantee, state the exact invariant, owner assembly, supported callers,
   allowed lifetime/thread/async behavior, and the compatibility policy. “Advanced” is a risk label,
   not a contract.
3. Show a minimal upstream-style test/PR which uses only the proposed contract. It must prove the
   desired behavior without importing Granville's transport, DI registrations, or runtime policy.
4. Demonstrate at least one independent use case, or explicitly acknowledge that this is a
   single-consumer request and make the API substantially narrower. One package's escape hatch is
   not enough reason to freeze a framework architecture.

## Second objection — the ambient-context API is dangerous and under-specified

`GrainContextScope.Enter(IGrainContext)` is the highest-risk part of the draft, not a small missing
operation. `RuntimeContext` is an internal mechanism used to enforce/flow runtime assumptions. The
critical review records why scheduler and activation semantics are central to Orleans' programming
model: missing turn-based execution and lifecycle behavior make Orleans-looking code unsafe
(critical review D5, lines 78–96). The draft says that an alternate runtime is responsible for its
own scheduler, lifecycle, and balanced scope use, but that merely transfers the risks to an
unreviewed implementation while Orleans exposes the foot-gun.

The stated negative rule — “not permission to bypass Orleans' scheduler invariants inside a normal
silo” — is not enforceable from the proposed signature. Nothing in it says:

- who may call `Enter`, whether it is allowed in a regular silo/client, or how that is rejected;
- whether the value is thread-local, `AsyncLocal`/execution-context-flowing, or otherwise scoped;
- whether awaits inside the scope are legal, and what happens to child work which escapes it;
- how a scope is tied to an activation, how a wrong/disposed context is detected, or whether nested
  scopes with a different activation are permitted;
- what happens on double disposal, out-of-order disposal, exceptions, cancellation, and concurrent
  turns; or
- whether the public scope is expected to preserve all behavior the current internal
  `SetExecutionContext`/`ResetExecutionContext` pair happens to provide.

“Nested scopes restore correctly” is one happy-path test, not a safety model. The spike proves that
the three internal `RuntimeContext` operations can be reached and says this is the one truly
irreducible internal (spike lines 113–115). It does not prove that publishing a general context
mutator is safe, nor does it supply the proposed scope semantics. The pitch must not present
accessibility as API justification.

At minimum I would expect a design for an *activation-construction-only* facility, if that is the
actual requirement, with a narrowly controlled caller/host boundary. If public code genuinely needs
to set ambient context, the proposal needs a comprehensive concurrency and misuse test matrix and
a clear explanation of why a DI-based grain-construction hook or a narrower activation abstraction
cannot solve it. Until then, this API should be rejected rather than accepted with a disclaimer.

## Third objection — the proxy-activation helper is a code-generation compatibility promise in disguise

The draft correctly identifies a real local problem: an `IGrainReferenceActivatorProvider` can
choose a generated proxy `Type`, while Granville currently has to discover and invoke a non-public
`(GrainReferenceShared, IdSpan)` constructor. But the sample helper merely moves that problem into
Orleans without defining its contract.

Questions the draft leaves unanswered:

- What validates that `proxyType` is a generated Orleans proxy compatible with `shared`, rather
  than an arbitrary type which happens to derive from `GrainReference`?
- Why are `Type`, `GrainReferenceShared`, and `GrainId` the right stable inputs? How are open and
  constructed generic interfaces, untyped references, observers, system targets, interface
  versioning, `Unordered`, and future generated-proxy forms handled?
- Does the helper promise dynamic-code-free, trim-safe, NativeAOT-safe activation? The appendix
  invokes AOT/trimming as a reason for the helper, but gives no test or compatibility commitment.
- Why should the helper return `GrainReference` rather than a type/interface-specific result, and
  what failure mode does it promise when code generation is absent or stale?

The proposed surface could be reasonable, but the API in the draft is not justified enough to
review. “Exact naming and whether it accepts a `Type` or interface metadata are open” asks the
maintainers to design the core of the feature. Bring two or three concrete alternatives with their
failure modes and a preferred option backed by a test. A likely better boundary may accept a grain
interface identity and leave generated-type selection private, but that needs investigation rather
than assertion.

This claim is also not grounded by the named research documents. The spike proves the public
metadata/proxy lookup route and recommends using it (lines 63–68, 78–82, 142–148, 210–216), but its
probe matrix contains no generated-proxy-construction probe and does not identify an Orleans-owned
public proxy factory as the missing irreducible API. The current source may demonstrate the
reflection/`DynamicMethod` workaround; the requested evidence set does not.

## The draft does not actually bound the support burden

The support-cost section is polite but insufficient. A maintainer cannot accept a permanent public
contract in exchange for “a small end-to-end contract test” and a statement that Granville owns its
transport. The hard cost is not UDP support. It is every future change to code generation, reference
identity, invokable pooling, serializer/session behavior, activation construction, runtime-context
flow, trimming, and DI composition that could silently break an extension using this seam.

Specific omissions:

- No proposed owner, repository location, issue triage agreement, release-support window, or
  process for breaking/reviewing changes that hit the SPI.
- No test matrix over Orleans-supported TFMs, trimming/NativeAOT (if claimed), generics, interface
  evolution/version skew, exceptions, observers, one-way calls, async enumerable calls, and
  co-hosted Orleans/RPC services. The one “trivial custom runtime” test cannot cover these.
- No statement that the contract test becomes mandatory for PRs touching code generation,
  activation/runtime context, reference activation, or serializer plumbing — nor a credible smaller
  list of upstream components it protects.
- No escape/rollback story if the first extension uncovers an incorrect contract. “Major version
  changes are allowed” is not an API proposal and may not match Orleans' public compatibility
  policy.
- The non-goals are useful, but they are mostly demands placed on the extension. They do not say
  what Orleans will have to test and retain. “Do not diagnose extension bugs until they reproduce”
  is not a meaningful boundary once a public Orleans API itself is the suspected regression.

The phrase “No new behavior is requested” (draft line 85) is particularly unconvincing. Promising
that keyed activators co-host safely, generated proxy construction remains possible, metadata
discovery remains stable, and ambient context can be entered/restored *is* new supported behavior,
even if the underlying types are currently public. The maintenance burden must be counted as such.

## Scope-creep risk the draft does not preempt

The document says it does not request transport, placement, clustering, persistence, scheduling, or
activation semantics. In practice the desired end-to-end scenario touches all their seams:

```text
generated code -> references -> metadata -> serializer -> context/activation -> invokable execution
               -> external transport and scheduler
```

When a user reports that one of those steps fails, an upstream maintainer cannot reliably classify
it as “Granville's transport” versus “our supported dispatcher SPI” without an exact contract.
The request will naturally expand to the first adjacent problem: generated-proxy variants, callback
references, interface-version compatibility, constructor injection, lifecycle callbacks,
interleaving, cancellation, or serializer reference tracking. The appendix even makes those
broader consequences part of the pitch (“generated and untyped references,” co-hosting, trimming,
ordinary `Grain` behavior), which undermines the claim that this is a two-helper request.

The critical review's D10 calls an upstream SPI “slow, uncertain,” and explicitly positions
`UnsafeAccessor` as a bridge while waiting (lines 156–169). That is the appropriate stance. The
issue should make the bridge and its own canary the primary operational plan, then ask whether a
*single precise* upstream affordance is desirable. It should not imply that the broad execution
pipeline is ready to be blessed now.

## Maintenance credibility is presently absent

As received, I have no objective reason to believe the requester can maintain either the upstream
contribution or the external integration:

- The draft has placeholders for the package, source commit, inventory, and version (lines 5–6).
  Its own drafting notes say the NuGet packages returned 404 and that the current implementation was
  not on the public default branch (lines 7–12). I cannot review local-only code or a future package
  as evidence for a permanent public API.
- “Granville already runs a release canary against each Orleans dependency update” (lines 149–152)
  is contradicted as an evidence claim by the spike: it **recommends** keeping the fork-exit probe
  green for each release (lines 152–154), rather than documenting an already-running canary or
  providing a CI result/history. The critical review predates that routine and describes upstream
  sync as stale and event-driven (D12, lines 188–196). A later roadmap may record progress, but the
  two sources requested for this review do not substantiate “already runs.”
- The contribution offer is a promise, not evidence. There is no public release history, immutable
  package/source link, CI badge or workflow, issue tracker/SLA, prior upstream contribution, named
  maintainer(s), compatibility test repository, or proof that an unrelated consumer exercises the
  seam.
- The pitch asks Orleans to trust the extension to own scheduler/lifecycle/operational semantics
  while offering no public statement of the semantic differences from Orleans. The critical review
  considered those differences important enough to require first-class documentation (D5,
  lines 78–96).

Before an upstream discussion, I would require a published prerelease whose source tag matches the
package, a reproducible public minimal sample, a public CI matrix which runs the dependency canary
against supported Orleans releases/previews, and an explicit statement of who will own the upstream
tests and review responses. A maintainer should be able to inspect those links before needing to
believe a sentence in the issue.

## Factual-grounding audit

| Draft claim | Assessment against the spike / critical review | Required correction or evidence |
|---|---|---|
| Generated `IInvokable` can be serialized, targeted, and invoked instead of using ordinal IDs/reflection (lines 39–52). | **Supported in substance.** Critical review D1 says the generated invokable carries identity and typed fields, Orleans serializes it, and Granville should deserialize, `SetTarget`, and `Invoke` it (lines 25–38). | Retain, but do not turn this implementation observation into an unstated public compatibility guarantee. |
| This path avoids every internal `Message`, gateway, placement, and connection-pipeline dependency (lines 50–52). | **Partly inferred.** D1 supports a separate wire path; neither source proves the full negative for all extension scenarios. | Say this is Granville's intended architecture, or prove it with a public dependency/integration test. |
| Granville rebuilt Orleans “solely” for IVT, then compiled its *complete integration* against stock 9.1.2/10.2.1 (lines 54–56). | **Overstated.** Critical review D10 supports IVT as the historical reason. The spike describes a Roslyn inventory compilation and representative probes, not a completed integration build/test on both versions (spike lines 24–34). | Link a completed public build/test matrix, or reduce to exactly what the spike did. |
| About 80% was copied composition; current stock-10.2.1 Granville has only the two listed unsupported remainders (lines 56–65). | **Mixed.** The roughly-80% analysis is supported (spike lines 8–14 and 54–61). The spike calls `RuntimeContext` the one truly irreducible internal and recommends a future restructure; it does not establish the current implementation's two-remainder state or test proxy construction. | Cite the completed migration/test results, and add a specific proxy-construction probe. Do not present the latter as spike-verified. |
| The old internal inventory disappeared and `CodecProvider`/`SerializerSessionPool` work without new APIs (lines 67–72). | **Partly supported as a recommendation, not completion evidence.** The spike identifies those two as public and says serialization needs no internal access (lines 63–68), then recommends reimplement/delete the rest (lines 142–151). | Distinguish “the spike's target design” from verified current state and link the relevant public test. |
| All listed types/constructors and the first three table rows are current public APIs suitable to bless (lines 84–86). | **Incomplete evidence.** The spike names several P4 types as public, and confirms `InterfaceProxies`; it does not establish the public status or direct-use suitability of every listed `IInvokable`, `ITargetHolder`, `Response`, `InvokeMethodOptions`, protected constructor, and metadata/composition relationship. | Cite official API docs/source with the intended assembly and add a per-type contract statement. Public accessibility is not enough justification. |
| No supported generated-proxy activation path exists; Granville duplicates a `DynamicMethod` implementation and needs a helper (lines 87, 183–186). | **Not traceable to the two named sources.** The spike discusses public proxy lookup but not the constructor workaround or a missing proxy helper. | Add an immutable source/test link which proves the workaround and compare concrete upstream alternatives. |
| A public scope is necessary because the `Grain` base constructor reads ambient context (lines 88, 116–118, 187). | **Supported only as a local need.** The spike says `RuntimeContext` is used so the `Grain` base constructor and context-reading code work (lines 113–115). It does not establish that a public mutable scope is the smallest/safe upstream answer. | Present alternatives and a detailed safety contract; do not claim necessity from an internal-access probe. |
| Public serializer APIs already carry generated invokables **and responses** (lines 90–91). | **Partly supported.** D1 supports generated invokable serialization. Neither named source specifically validates the broader response claim as an SPI guarantee. | Provide a public end-to-end serializer test, including exceptions and response types. |
| Reflection/`DynamicMethod` makes AOT/trimming unnecessarily difficult (lines 183–186). | **Plausible but not established for this workaround.** The spike says reflection/`DispatchProxy` are not NativeAOT-friendly (lines 126–134), but does not test generated proxy construction under trim/AOT. | Either remove the claim or provide a trim/AOT reproduction and state the requested guarantee. |
| Granville already runs an Orleans-release canary and will test previews (lines 149–152). | **Not supported by the requested sources.** The spike recommends a future canary; the critical review describes stale upstream synchronization. | Link CI history/workflow and package/source releases. Until then use a future-tense commitment, not “already.” |
| The helper/context contract may change on normal Orleans major boundaries (lines 139–147). | **Unsupported policy assertion.** Neither source establishes an Orleans compatibility policy for this proposed API. | Ask maintainers what policy they would accept; do not propose it as settled. |
| #10074 is a normal connection-path networking change and is orthogonal (lines 170–174). | **Not traceable to either named source and only partly externally checked.** A GitHub search on 2026-07-13 shows #10074 open as “feat(networking): introduce message-oriented networking transports,” but that title does not prove the architectural orthogonality claim. | Keep this as a question, not an assertion; re-read the PR immediately before posting and link the exact design/maintainer guidance. |

## Minimum bar for a revised issue

I would not advise revising prose alone. A credible next draft needs the following evidence and
narrowing first:

1. Public immutable package, source tag, fork-exit inventory, and a reproducible minimal sample.
2. A CI-linked release canary covering supported Orleans versions and previews, with a named owner
   and a record of how regressions are triaged.
3. A test-only proof that all behavior except the *one* requested new primitive uses current public
   APIs. Do not bundle the proxy and context asks unless both survive this exercise.
4. A narrowly specified proxy API proposal with validation/failure/generic/AOT behavior and an
   alternative analysis.
5. A separate ambient-context design with caller restrictions and tests for nested, exceptional,
   async, concurrent, and misuse paths — or a narrower construction hook which avoids making a
   general context writer public.
6. An explicit upstream maintenance proposal: ownership, CI location, review/triage expectations,
   supported test scope, and the precise compatibility guarantee.

Until then the responsible maintainer answer is: **continue using the local `UnsafeAccessor` bridge
and its canary; do not make this internal execution pipeline a public Orleans commitment.**

---

## Stage 3 dispositions (2026-07-13)

The Stage 2 findings above are preserved as the review of the original draft. All objections were
accepted as relevant to this audience; none was dismissed as off-base. The revised
`DRAFT-ISSUE.md` is intentionally a different and much narrower proposal. It remains a local draft
and is explicitly gated from posting until its public-evidence placeholders resolve.

### Disposition 1 — the request was not small or bounded

**Accepted; addressed by removing scope.** The revised draft no longer asks Orleans to support the
interaction of the original fifteen-plus public types, to “bless” an invocation/reference pipeline,
or to accept two new helpers. It asks for one operation:
`GrainActivation.CreateInstance(IGrainActivator, IGrainContext)`.

The draft now:

1. assigns the proposed API to `Orleans.Runtime.dll` / `Microsoft.Orleans.Runtime`;
2. limits supported callers to infrastructure performing unpublished activation construction;
3. specifies null handling, exact invocation count, same-thread synchronous behavior, exception
   propagation, nesting, restoration, concurrency, lifetime, and the exact compatibility invariant;
4. says explicitly that storage mechanism, wire behavior, code generation, reference activation,
   serializer behavior, DI composition, scheduling, and activation publication are outside the
   contract;
5. makes an upstream-only proof a hard pre-post gate and lists the contract-test matrix; and
6. acknowledges Granville as the only demonstrated external consumer and accepts “keep the local
   bridge” as a reasonable maintainer decision.

This disposes the four “what I would ask” items directly: the asks are split by deleting the proxy
ask, the remaining contract is concrete, the proof is required before posting, and no independent
consumer is implied.

### Disposition 2 — the ambient-context API was dangerous and under-specified

**Accepted; addressed by replacing the API.** The public `Enter`/`Scope` proposal was removed. The
replacement does not expose `RuntimeContext`, a setter, an arbitrary callback, a disposable token,
or an awaitable scope. Orleans would install and restore context internally only around one
synchronous `IGrainActivator.CreateInstance` call.

The revised contract answers the specific safety questions:

- the supported use is construction of an unpublished activation; it does not claim a host-level
  authorization check which the signature could not enforce;
- storage and flow are explicitly not public behavior;
- awaits and escaping child work are outside the guarantee, and no context remains after the
  synchronous callback returns;
- context lifecycle validity and concurrent reuse remain the activation owner's responsibility;
- there is no public disposal operation to double-dispose or reorder;
- nesting is LIFO; exceptions restore then propagate; concurrent test threads remain isolated; and
- lifecycle, scheduling, attachment, publication, and disposal are expressly not performed.

The draft also compares four alternatives and explains why the construction wrapper is preferred
over a general scope, changing only `DefaultGrainActivator`, delegating context management to every
activator, or imposing a special user-grain constructor.

### Disposition 3 — proxy activation hid a code-generation promise

**Accepted; addressed by deleting the ask and every supporting claim.** The revised draft requests
no generated-proxy factory, does not accept a proxy `Type`, makes no generic/interface/observer/system
target promises, and makes no trimming or NativeAOT argument about `DynamicMethod`. Generated proxy
construction and constructor/type shapes are explicit non-goals. Granville's local proxy
construction remains Granville's responsibility and cannot expand this helper's contract.

### Disposition 4 — the support burden was not bounded

**Accepted; addressed for the one-helper scope.** The revised draft names:

- the owning assembly/package and supported caller;
- seven upstream contract tests, run on every TFM Orleans CI already covers;
- the three adjacent areas whose changes must keep those tests green: ambient-context handling,
  `IGrainActivator` invocation, and activation construction;
- the broad areas those tests do not protect: code generation, references, serialization,
  networking, and scheduling;
- the exact behavioral compatibility promise, with Orleans' existing public-API policy governing
  the signature and no invented major-version policy;
- a possible established Orleans experimental-API convention as the only incubation option—if no
  such convention exists, the draft prefers no API over a bespoke weak tier; and
- contribution, review, minimal-reproduction, external-canary, and support ownership. Orleans
  retains repository governance and is not asked for a Granville SLA.

The broad matrix requested in Stage 2 is no longer relevant: generics, interface version skew,
observers, one-way calls, async enumerables, serializer responses, keyed coexistence, trimming, and
NativeAOT are outside this construction helper's contract rather than untested promises.

### Disposition 5 — scope creep was not preempted

**Accepted; addressed by making the accessor bridge the primary operational plan.** The revised
opening says this is not an alternate-dispatcher SPI, the non-goals explicitly exclude every
adjacent seam named by the review, and the one-row breakage appendix maps only ordinary grain
construction. If maintainers decline, Granville keeps its startup-checked accessor and per-release
canary. The draft no longer uses the broader execution pipeline as an argument for upstream
support.

### Disposition 6 — maintenance credibility was absent

**Accepted; structurally addressed, with evidence still a posting gate.** The revised drafting notes
forbid posting until all of these are public and immutable:

- a resolving prerelease package and matching source tag;
- fork-exit inventory, HelloRpc, semantic-differences documentation, and the precise workaround in
  that tag;
- a green CI run for the tag covering the binding canary, RPC tests, and HelloRpc; and
- an upstream-style proof which imports no Granville transport, DI, or scheduler code.

The public-facing draft links those artifacts, names `{{maintainer handle}}` as owner, states what
that owner will contribute and review, and avoids an Orleans or Granville SLA claim. Until the
placeholders resolve, the original “not ready to post” conclusion still applies. This is an explicit
unresolved evidence gate, not an unsupported credibility assertion.

### Disposition 7 — factual-grounding audit

Each audited claim from the original table has an explicit outcome:

| Original audited claim | Stage 3 disposition |
|---|---|
| Generated `IInvokable` can be serialized/targeted/invoked. | Removed from the justification. The revised non-goals deny any invokable compatibility request. |
| The path avoids every internal messaging/placement dependency. | Removed; no negative claim about the full dispatcher pipeline remains. |
| Granville rebuilt solely for IVT and completed both stock-version integrations. | Removed. The revised evidence is tied to a matching public package/tag/CI run before posting. |
| Roughly 80% was copied composition and only two unsupported remainders remain. | Removed. The draft makes only the narrower RuntimeContext construction claim, gated on the immutable inventory and workaround links. |
| The old inventory disappeared and public serializer services suffice. | Removed; serializer behavior is an explicit non-goal. |
| The original public type groups are suitable to bless jointly. | Rejected by scope reduction; the draft explicitly says it is not asking for that guarantee. |
| No proxy activation path exists and Granville duplicates DynamicMethod. | Removed from the proposal; proxy construction is an explicit non-goal. |
| A general public ambient scope is necessary. | Replaced with the construction-only wrapper and a detailed alternative/safety analysis. |
| Public serializer APIs carry invokables and responses. | Removed; no serialization claim supports the request. |
| The proxy workaround creates AOT/trimming difficulty. | Removed; the draft requests no new trimming or NativeAOT guarantee. |
| Granville already runs a release canary and will test previews. | Replaced with an immutable green-CI link which is a hard pre-post gate. No preview-testing promise remains. |
| The SPI may change on normal major-version boundaries. | Removed. The draft defers to Orleans' existing public-API policy and offers only an already-established experimental convention, if one exists. |
| #10074 is architecturally orthogonal. | Removed. The revised draft makes no transport-related-work claim. |

### Disposition 8 — minimum bar for a revised issue

**Accepted.** Items 1–3 and 6 are now hard pre-post gates or concrete draft sections:

1. package, tag, inventory, and minimal-sample links must resolve and agree;
2. a green public release-canary run and named owner are required;
3. the upstream-style proof must use only the one proposed primitive; and
4. ownership, CI location, regression scope, compatibility, and triage responsibilities are
   explicit.

Original item 4 is satisfied by removing the proxy proposal instead of trying to rescue it.
Original item 5 is satisfied by replacing the public context scope with the synchronous
construction wrapper and its success, nesting, exception, concurrency, null, and boundary tests.
The revised issue therefore follows the review's closing recommendation: the local accessor/canary
remains the default, and upstream is asked about one precise affordance rather than the internal
execution pipeline.
