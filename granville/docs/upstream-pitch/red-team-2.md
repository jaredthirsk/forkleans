# WP5.2 Stage 4 — second skeptical-maintainer red-team read

**Review date:** 2026-07-13
**Verdict:** **Not ready to post.** The revision genuinely deletes the broad
dispatcher/reference/proxy request and describes the remaining operation far more precisely. That
is real progress. It does not, however, make the ambient-context objection go away: a public
`IGrainActivator` is an arbitrary synchronous callback in an interface-shaped wrapper. The proposed
helper therefore grants substantially the same authority as the rejected scope for the duration of
that callback, without an enforceable caller or activation boundary. The evidence and proof gates
also remain wholly unfulfilled in the current draft.

I would keep the local accessor bridge and decline this API as written. I would not move to a
prose-only final revision: the open objections require a different boundary, an implementation
demonstration, and public evidence.

## What round 1 genuinely fixed

The dispositions are not just cosmetic in these respects:

- The request is no longer a request to bless Granville's whole invocation/reference/serializer
  composition. The proxy helper and every proxy/AOT claim were removed.
- The proposed owner, arguments, synchronous invocation, restoration, nesting, exceptions, and
  non-goals are much more concrete than in round 1.
- The draft is candid that Granville is the only demonstrated consumer, that Orleans may reasonably
  say no, and that the local bridge remains the operational fallback.
- It no longer claims a release canary, a published package, or a broad compatibility guarantee as
  present fact. Instead, it makes those items pre-post gates.

So the proxy objection is genuinely resolved by deleting the ask, and the old sprawling-SPI claim is
genuinely resolved by removing it. The central context-safety, evidence, and necessity objections
are only partly addressed or remain open.

## V2-1 — the proposed helper is still a general ambient-context execution scope

**Severity: critical.  Round-1 ambient-context objection not resolved; it is rephrased.**

The draft says that it does not expose an arbitrary callback and that this omission is its safety
boundary (DRAFT-ISSUE.md lines 98–100 and 119–120). The signature disproves that claim.
`IGrainActivator` is public and its `CreateInstance(IGrainContext)` method can run arbitrary user
code before returning. Any caller can supply an activator which invokes a stored delegate, executes
application code, calls services, or starts work, then returns any object. Conceptually:

```csharp
sealed class CallbackActivator(Action<IGrainContext> action) : IGrainActivator
{
    public object CreateInstance(IGrainContext context)
    {
        action(context);
        return new object();
    }

    public ValueTask DisposeInstance(IGrainContext context, object instance) => default;
}
```

`GrainActivation.CreateInstance(new CallbackActivator(action), context)` is an arbitrary,
synchronous `RuntimeContext` scope. It differs from `Enter` only in shape and lifetime, not in who
can execute code while the supplied context is ambient. The draft expressly has no caller
authentication, and “infrastructure which owns activation construction” is documentation rather
than a condition the helper can check. Nor can it determine whether an arbitrary public
`IGrainContext` represents an unpublished activation rather than a live one.

That is important beyond malicious use. `IGrainContext` exposes activation services, lifecycle,
scheduler, message receipt, activation/deactivation, and migration operations. Arbitrary activator
or constructor code can use those facilities while the helper has installed a context that Orleans
has not attached, scheduled, or validated. Calling the callback through an established activation
interface does not make those effects construction-only. The original concern was not merely
double-disposing a token; it was publishing a way to make Orleans ambient state authoritative
outside the normal activation/scheduler path.

The proposed “boundary test” cannot establish the claimed safety boundary. A spy can show that the
helper itself does not call lifecycle or scheduling APIs, but cannot show that a custom activator,
a grain constructor, or work it initiates does not. The normal `Grain<TState>` construction path
also reads the ambient context's lifecycle and subscribes an observer, so a test must distinguish
the helper's own behavior from required constructor behavior before it can make a meaningful
negative claim.

This is the decisive issue. If Orleans is willing to publish a synchronous arbitrary-code ambient
context facility, the issue should say so plainly and defend that authority with misuse and
co-hosting analysis. If that authority is unacceptable, this helper is not a safe substitute for
the rejected scope. A boundary which admits only Orleans-owned activation machinery would not help
an external activation runtime, so the local bridge may be the honest outcome.

## V2-2 — the async/storage contract is internally inconsistent

**Severity: high.  New contract defect.**

The threading row says both that child-work flow has no promise and that “no context remains
installed for work performed after `CreateInstance` returns,” while the compatibility row makes the
storage mechanism explicitly non-contractual (`ThreadStatic`, `AsyncLocal`, or otherwise;
DRAFT-ISSUE.md lines 94–96). Those statements cannot all be a stable contract.

With the current `ThreadStatic` implementation, queued work normally does not inherit the ambient
value. An `AsyncLocal`-based implementation could capture the value into child work queued during
construction, allowing it to observe the context after the helper returned. That would either
violate the “no context remains” promise or make changing the storage/flow implementation a
behavioral breaking change. Conversely, if child-work behavior is genuinely unspecified, the draft
cannot promise its absence.

The API needs to choose and test one rule: for example, a narrowly stated same-thread restoration
guarantee with child-work behavior unspecified, or an explicit no-flow guarantee that fixes the
implementation constraint. It also needs to say what is permitted when an activator re-enters the
helper while running on an Orleans scheduler thread or passes a live context; LIFO restoration alone
does not answer the scheduler-semantics question.

## V2-3 — the motivating implementation does not demonstrate this proposed abstraction

**Severity: high.  New evidence/fit objection.**

The checked-in Granville construction site does not use `IGrainActivator` or
`DefaultGrainActivator`. `SimpleRpcGrainContext` directly wraps
`ActivatorUtilities.CreateInstance(ActivationServices, grainClass)` in the two
`RuntimeContext` calls. A search of Granville's ordinary RPC server source finds no use of
`IGrainActivator` for this path.

That does not prove the helper cannot be adopted, but it means the claimed minimal boundary is not
yet demonstrated by the consumer asking for it. The required “upstream-style proof” intentionally
excludes Granville DI, while the real path's constructor activation is DI-driven. A toy custom
activator can prove `try/finally`; it cannot prove that Granville can replace its accessor with the
proposed API without changing activation-service, constructor-selection, error, or disposal
semantics.

Before this is an upstream issue, show the actual Granville change: construct the appropriate
`IGrainActivator`, call the proposed helper at its real activation site, and run the existing
ordinary-grain and DI cases against it. If that requires a Granville-specific activator or another
public Orleans surface, then the one-helper claim is incomplete. If it does not, link the small
diff and a test which fails when the helper is removed.

## V2-4 — the necessity case remains preference, not an upstream justification

**Severity: medium.  Round-1 bounded-support objection only partly resolved.**

The draft identifies a real compatibility benefit: an ordinary parameterless `Grain` receives its
context without every grain class adopting an alternate constructor convention. But the existence
of that convenience for one external runtime is not yet a reason for Orleans to commit a public
ambient-context API.

The protected `Grain(IGrainContext, IGrainRuntime?)` constructor and an external runtime's own
activator/constructor policy are meaningful alternatives, not merely undesirable outcomes. The
draft says the special-constructor fallback prevents ordinary grain classes from activating
unchanged, but supplies no public migration sample, cost, or independent consumer demonstrating
that this compatibility requirement is worth freezing an Orleans boundary. The sole consumer must
make the trade-off concrete: which supported grain patterns fail, what source change is otherwise
required, and why a controlled Granville adaptation is worse than the proposed permanent public
contract.

## V2-5 — the evidence and maintenance objections are accurately deferred, not addressed

**Severity: high for posting readiness.  Round-1 objection remains open in the current draft.**

The drafting notes are commendably strict, but every public artifact in the issue is still a
placeholder: package, immutable source tag, sample, workaround source, activation source, upstream
proof, canary, versions, and named contributor. A rule not to post until evidence exists is not the
evidence a first-time maintainer needs to assess a public API.

There is also a remaining grounding problem in the public text. “Granville's completed
stock-package migration” (lines 59–60) is stronger than the linked fork-exit spike alone: that
document is a research/prototype GO decision and recommends further restructuring. It is not a
published integration proof for this exact helper. Until an immutable tag contains both the actual
Granville adoption described above and a green canary, the sentence should not appear as a completed
fact.

The named upstream tests and contribution offer improve the maintenance story, but they remain a
proposal to future maintainers, not a demonstrated test PR, owner, or triage history. This is fine
for a local drafting checklist; it means the current document remains explicitly unpostable.

## V2-6 — the support boundary still needs a more honest description

**Severity: medium.  Round-1 scope-creep objection only partly resolved.**

The non-goals successfully disclaim Granville's transport and broad dispatcher pipeline. They do
not confine the helper to those non-goals. The requested behavior deliberately installs the same
ambient state that constructors and context-aware code use, and accepts the full public
`IGrainContext`/custom-activator surface. Future reports about activation-service visibility,
`Grain<TState>` lifecycle subscription, scheduler use during construction, reentrancy, or context
flow will therefore be plausible regressions of the helper contract, not automatically Granville
transport issues.

The proposed test list is a good start for restoration mechanics, but it does not establish the
classification boundary when those interactions arise. In particular, “does not schedule” and
“unpublished activation” must either be enforceable preconditions, explicitly unsupported misuse
with defined consequences, or removed as assurances. A public API cannot rely on a caller's intent
to maintain its support boundary.

## Round-1 disposition check

| Round-1 objection | Second-read assessment |
|---|---|
| Broad jointly supported SPI | **Addressed.** It was deleted rather than papered over. |
| General ambient-context scope | **Not addressed.** `IGrainActivator` makes the helper an arbitrary synchronous ambient scope in practice (V2-1). |
| Generated-proxy API/codegen promise | **Addressed.** It was deleted, including its evidence and AOT claims. |
| Unbounded support burden | **Partly addressed.** The proposed test/ownership scope is smaller, but the real context authority and classification burden remain (V2-1, V2-6). |
| Scope creep into the external dispatcher | **Partly addressed.** The issue no longer asks for that pipeline, but construction-time context interactions still create an adjacent Orleans-runtime support surface. |
| Maintenance credibility and factual grounding | **Not addressed for posting.** The draft explicitly defers it to unresolved public gates (V2-3, V2-5). |
| Minimum evidence/proof bar | **Not met.** It is now enumerated clearly, but none of the required artifacts or the actual-consumer proof is linked. |

## What would change my conclusion

1. Resolve the authority question first. Either demonstrate a boundary that cannot be repurposed
   as an arbitrary ambient-context callback, or describe and justify the helper as precisely that
   capability. Do not claim that accepting `IGrainActivator` avoids arbitrary code.
2. Make the thread/async contract coherent and testable, including child work, re-entry, live
   contexts, and co-hosted scheduler-thread misuse.
3. Demonstrate the actual Granville refactor using this exact API, with its real DI construction
   path and ordinary/stateful grain cases—not only an isolated upstream-style fixture.
4. Complete the public, immutable package/tag/sample/canary/proof gates and replace the
   completion claims with evidence that directly supports them.
5. Provide a concrete comparison with the public constructor-based fallback and evidence that
   unchanged ordinary-grain compatibility is worth the public API's continuing cost.

Until then, the responsible first-time-maintainer answer remains: keep the startup-checked local
accessor bridge and canary; do not add `GrainActivation.CreateInstance` to Orleans.

---

## Stage 5 dispositions (2026-07-13)

The Stage 4 review above is preserved verbatim. The final automated revision accepts every finding
as relevant. It does **not** claim that prose can supply the missing public evidence or make
constructor-time ambient authority disappear.

The revised draft withdraws `GrainActivation.CreateInstance(IGrainActivator, IGrainContext)`. Its
preferred candidate, if Orleans wants any public boundary, is now a non-virtual operation on the
concrete `DefaultGrainActivator`:

```csharp
DefaultGrainActivator.CreateInstanceWithAmbientContext(IGrainContext context)
```

This confines the supported activation policy to Orleans' default activator and rejects calls when
the calling thread already has an ambient context. The draft explicitly says that this is **scope
reduction, not an authority sandbox**: a configured grain constructor remains arbitrary code and
can use every facility exposed by the supplied context. “No API; keep the accessor or change grain
constructors” is presented as an equal—and default—outcome.

### V2-1 — general ambient-context execution scope

**Accepted; the misleading safety claim was removed, and the API boundary was changed.**

The revised draft no longer says that omitting a callback makes construction safe. It uses neither
an arbitrary callback nor a custom `IGrainActivator`; the candidate invokes only the concrete
`DefaultGrainActivator` path configured for an `IGrainBase` type. It also proposes an enforceable
entry check: any non-null current Orleans context causes `InvalidOperationException` before the
constructor runs, so an active Orleans turn cannot be temporarily replaced and nested calls are
not supported.

This does not eliminate the review's authority concern. A grain constructor can itself invoke a
delegate, use services/lifecycle/scheduler members, or start work. Nor can the method authenticate
the caller or prove that a context passed from another thread is unpublished. The draft now states
each limitation directly and asks whether Orleans wants that trusted-infrastructure primitive at
all. No further signature useful to an external owner can both construct an *unchanged* ordinary
`Grain` and prevent its constructor from running under the context it needs. If that authority is
unacceptable, the recorded disposition is to add no API—not to disguise the scope again.

**Remaining human decision:** whether the narrower default-activator policy is worth the admitted
ambient authority. This cannot be settled by another automated prose revision.

### V2-2 — inconsistent async/storage contract

**Accepted; addressed.**

The contradictory promise that “no context remains” for all post-return work is gone. The contract
now guarantees only restoration on the calling thread. Child-work flow is explicitly unspecified,
and callers/constructors cannot rely on either flow or non-flow; the storage mechanism may change
only while preserving the stated calling-thread and concurrent-call behavior.

Re-entry from an Orleans scheduler thread has a defined result: the non-null ambient check rejects
it before changing state. Nested calls are likewise rejected instead of promising LIFO behavior.
A live or foreign context smuggled in from another context-free thread cannot be detected through
the public contract; it is explicitly unsupported and may expose or mutate that context. This is a
documented limitation of the candidate, not an assurance based on caller intent.

### V2-3 — motivating implementation did not demonstrate the abstraction

**Accepted; deliberately left as an unresolved pre-post implementation gate.**

The draft no longer treats an isolated upstream fixture as consumer proof. Before posting, an
immutable Granville tag must show the real `SimpleRpcGrainContext` DI path using the exact concrete
candidate and preserving:

- ordinary implicit-base `Grain` construction;
- constructor injection and Orleans constructor/facet selection;
- activation failure and context restoration;
- lifecycle behavior; and
- deactivation/disposal.

The draft says to abandon or revise the one-method request if that change needs any second Orleans
surface. It also removes “completed stock-package migration” as proof of this new candidate and
requires a separate upstream-only contract proof. Granville has no genuine production
`Grain<TState>`/persistence case—persistence is deliberately outside its semantics—so the draft
does not invent one. Instead, the upstream proof must construct a parameterless `Grain<TState>` and
observe its lifecycle interaction because the proposed default activator does not exclude that
type. This makes the adjacent support risk testable without falsely calling it Granville evidence.

This pass does not fabricate those artifacts. The method does not exist upstream, and implementing
and publishing a real adoption branch/package is work outside a documentation-only final revision
and its approval boundary. Therefore V2-3 remains a posting blocker even though the evidence
required to close it is now exact.

### V2-4 — necessity remained preference

**Accepted; the trade-off is now concrete, but its value remains for humans to judge.**

The draft compares four outcomes. The public-only fallback for an ordinary `Grain` is specified:
each RPC grain must add an `IGrainContext`-aware constructor which explicitly calls the protected
base constructor, and Granville must supply that argument. That loses unchanged sharing of grain
classes across Orleans and Granville. The draft requires a public migration diff which demonstrates
the source and activation-factory changes instead of merely calling them inconvenient.

Stateful base-class behavior and other ambient consumers are explicitly included in the upstream
risk/proof while being excluded from Granville's motivating feature claim. Most importantly, the
draft now says that—with only one external consumer—the constructor migration may be cheaper than a
permanent Orleans API. It asks for a maintainer judgment instead of asserting that compatibility
convenience settles the balance.

The migration sample is still a placeholder, so the concrete evidence portion of V2-4 remains part
of the pre-post gate.

### V2-5 — public evidence and maintenance credibility

**Accepted; still unresolved and intentionally blocking publication.**

The drafting checklist now additionally requires immutable links for the real activation site,
the actual-consumer adoption diff, `DefaultGrainActivator` source, and the constructor-fallback
sample. One matching package/tag/CI run must exercise the binding canary, RPC suite, actual
activation-adoption cases, and HelloRpc. The public text calls this a *proposed evidence package*,
not a completed public integration, until those links resolve.

None of those placeholders was replaced in this pass. Publishing packages, tags, CI evidence, an
upstream proof branch, or a contributor identity requires external state and human authority which
this prompt expressly does not grant. The final draft therefore remains **not ready to post**.

### V2-6 — honest support boundary

**Accepted; addressed as a risk statement instead of a false confinement claim.**

The old “boundary test” and the assurance that an activator/constructor cannot schedule or invoke
lifecycle behavior were removed. The revised contract distinguishes only the helper's direct
steps from arbitrary constructor behavior and says constructor interactions with the full public
`IGrainContext` are part of the candidate's Orleans support risk. They cannot automatically be
classified as Granville transport bugs. The upstream proof now includes `Grain<TState>` lifecycle
interaction as a positive demonstration of that support surface, not a negative “does not invoke
lifecycle” assertion.

Two boundaries are enforceable: custom activators are excluded by the concrete receiver type, and
an already-active ambient context is rejected. Context provenance, publication state, and what
constructor code does are not enforceable; the draft admits that plainly. If those remaining
preconditions make the support surface unacceptable, its stated outcome is no API.

## Stage 5 outcome

The prose defects in V2-1/V2-2/V2-4/V2-6 have been addressed without pretending the underlying
trade-off vanished. V2-3 and V2-5 remain real implementation/evidence blockers, and V2-1 retains a
human API-policy decision about the admitted constructor-time authority. The final automated round
is complete, but the issue is intentionally **not postable**. Stage 6 should verify these
dispositions and return any remaining material concern to the human; it must not trigger another
automated revision.

---

## Stage 6 final verification (2026-07-13)

**Verdict: return this draft to the human; do not post it and do not start a third revision.**

The final revision is substantially more candid and bounded than the Stage 4 draft. It correctly
removes the custom-`IGrainActivator` wrapper, the callback-safety claim, the absolute child-work
claim, the broad dispatcher request, and all pretence that its evidence gates have been satisfied.
Those are genuine improvements. It is nevertheless still an unpostable local draft: the remaining
authority decision is material, and the real-consumer and public-evidence gates are visibly
unfulfilled. The prescribed outcome is a human maintainer decision, not more wording.

### Verification of the Stage 5 dispositions

| Disposition | Final verification |
|---|---|
| **V2-1 — ambient-context authority** | **Accurately restated, not resolved.** The candidate no longer accepts a custom `IGrainActivator`, and the explicit active-context rejection is a meaningful co-hosting guard. However, `DefaultGrainActivator` is itself public and publicly constructible from any `IServiceProvider` and `Type`; its normal `CreateInstance` invokes the configured type's constructor. The proposed `IGrainBase` check still permits an external caller to supply its own grain implementation, whose constructor is arbitrary code. Thus the concrete receiver excludes a custom *activator* implementation, but does not turn the operation into a trusted-caller boundary or materially prevent arbitrary code from running under a supplied context. The draft now says this plainly. Whether Orleans wants to publish that authority remains a material human API-policy decision. |
| **V2-2 — async/storage contract** | **Addressed as a contract correction.** The final table limits restoration to the calling thread, makes child-work flow unspecified, rejects an already-ambient calling thread, and expressly treats context provenance as unsupported. That is internally coherent. The current `RuntimeContext` is `[ThreadStatic]`, which is consistent with the stated calling-thread behavior; the proposed API has not been implemented or tested, so this verifies the wording rather than a delivered contract. |
| **V2-3 — motivating implementation fit** | **Still an explicit posting blocker.** `SimpleRpcGrainContext` still directly calls `ActivatorUtilities.CreateInstance` inside the accessor's set/reset pair. It does not create or use `DefaultGrainActivator`. The two paths can differ in constructor selection and facet argument handling, so the required real-DI adoption diff and behavior tests are necessary, not ceremonial. Neither exists in the draft or at a linked immutable artifact. |
| **V2-4 — necessity and fallback** | **Improved, but unresolved for a human.** The draft gives the public protected-constructor fallback and admits that one external consumer may not justify a permanent API. The promised representative migration diff is still a placeholder, so its actual cost and coverage have not been established. This is not a prose defect to revise again; it belongs in the same pre-post evidence package and in maintainer judgment. |
| **V2-5 — public evidence and maintenance** | **Unresolved and independently blocks posting.** All package, tag, source, sample, canary, proof, fallback, version, and owner links remain `{{...}}` placeholders. The drafting notes correctly call them hard gates and make no false completion claim, but a first-time maintainer cannot evaluate or accept a public API proposal without them. |
| **V2-6 — support boundary** | **Addressed as an honest risk statement, not falsely closed.** The non-goals no longer pretend constructor behavior, context provenance, lifecycle, or scheduling effects are outside Orleans' concern. The concrete receiver and pre-existing-context check are the only enforceable limits described; the remaining support surface is expressly part of the requested authority. That is the right characterization, but it reinforces rather than removes the V2-1 policy question. |

### Fresh-maintainer findings

The claimed narrowing is real in one limited sense: calls route through the existing default
activator implementation rather than an arbitrary `IGrainActivator`. It is not a caller or
activation-ownership boundary. Since the default activator has a public `(IServiceProvider, Type)`
constructor, a caller need not obtain an Orleans-configured instance; it can create one for its own
type and service provider. A prospective method cannot infer that the receiver represents a
published Orleans activation. The proposed `IGrainBase` precondition narrows neither the supplied
context's provenance nor the arbitrary-code concern, because an external implementation can supply
an `IGrainBase` type whose constructor invokes arbitrary code. This is a concrete confirmation of
the admitted V2-1 limitation, not a newly fixable wording issue.

The factual implementation claims which the draft does make check out: `DefaultGrainActivator` is
public in `Orleans.Runtime`, `RuntimeContext` is internal and currently thread-static, normal
Orleans activation sets/restores it around `IGrainActivator.CreateInstance`, and Granville's real
site currently uses the internal accessor around DI-driven construction. The gap therefore exists,
but evidence that this particular public shape closes it without changing Granville behavior does
not yet exist.

The final question is now suitable for a human to decide *after* the hard gates are satisfied. At
present the appropriate disposition is **no post**: retain the startup-checked bridge or pursue the
constructor-convention fallback unless a human first accepts the permanent ambient-authority
surface and then supplies the required adoption, proof, package/tag, sample, canary, and ownership
evidence. No automated third revision is warranted.
