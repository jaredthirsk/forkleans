# Drafting notes — remove before posting

This is a local draft only. Do not post it without a human edit.

The round-two review found that wrapping a public `IGrainActivator` did not remove the authority of
the rejected ambient-context scope: an activator is an arbitrary callback. This revision withdraws
that API. It presents a narrower candidate on the concrete `DefaultGrainActivator`, admits that any
unchanged grain constructor still runs arbitrary code with the supplied context ambient, and treats
“add no API” as a fully acceptable outcome. That is a scope reduction, not an authority sandbox.

Treat all of the following as hard pre-post gates:

- Replace `{{Granville NuGet URL}}`, `{{Granville source tag URL}}`,
  `{{fork-exit inventory URL}}`, `{{HelloRpc URL}}`, `{{release-canary CI URL}}`,
  `{{Granville activation site URL}}`, `{{Granville adoption diff URL}}`,
  `{{Orleans activation source URL}}`, `{{DefaultGrainActivator source URL}}`,
  `{{upstream proof URL}}`, `{{constructor-fallback sample URL}}`, `{{Granville version}}`,
  `{{Orleans version}}`, and `{{maintainer handle}}` with public, immutable links or values.
- Verify that the prerelease package resolves, its repository metadata points to the same immutable
  source tag, and that tag contains the inventory, HelloRpc, semantic-differences documentation,
  activation site, adoption proof, and release-canary workflow named below.
- Publish a green CI run for the tagged commit. It must run the fork-exit binding canary, the RPC
  tests, the real activation-adoption cases, and HelloRpc against the package graph represented by
  the tag. A local script or a promise to add CI is not evidence.
- Demonstrate the actual Granville refactor at `SimpleRpcGrainContext`: use the concrete
  `DefaultGrainActivator` candidate at the real DI-driven construction site and preserve ordinary
  grain, constructor-injection, failure, lifecycle, and disposal behavior. A toy activator is not a
  substitute. If the proposed API cannot support that diff by itself, revise or abandon the ask.
- Publish the minimal upstream-style proof linked as `{{upstream proof URL}}`. It must exercise the
  exact candidate and the contract/misuse cases below, without Granville transport, DI, or scheduler
  code. It must include the context/lifecycle interaction of a parameterless `Grain<TState>` even
  though Granville does not use Orleans persistence as a motivating feature.
- Publish the constructor-fallback sample. It must show the source and activation-factory changes
  needed to replace the accessor for representative Granville grains, rather than describing the
  fallback only as an inconvenience.
- Confirm the current assembly/package locations and activation sequence against the Orleans
  version being discussed. This draft proposes `Orleans.Runtime.dll` /
  `Microsoft.Orleans.Runtime` because that is where `DefaultGrainActivator` currently lives.
- Have a human decide that the unavoidable constructor-time ambient authority is worth discussing
  upstream. If not, retain the accessor and do not post an API proposal.
- Re-run the proof and canary immediately before posting. If any gate is still a placeholder, leave
  this as a local draft.

---

# Design question: should `DefaultGrainActivator` expose ambient grain construction?

Hello Orleans maintainers,

I would appreciate guidance on one grain-construction gap for external activation owners. My
preferred API candidate is deliberately limited to Orleans' concrete `DefaultGrainActivator`, but
I want to state its authority up front: an unchanged `Grain` constructor is arbitrary user code,
and it would run while the supplied `IGrainContext` is ambient. This is not a sandbox or a way to
authenticate callers. If Orleans does not want to make that capability public, “keep the local
bridge” is a complete and reasonable answer.

I maintain **Granville.Rpc** ([prerelease]({{Granville NuGet URL}}),
[source tag]({{Granville source tag URL}}), [minimal sample]({{HelloRpc URL}})). It is the only
demonstrated external consumer behind this question. Granville uses Orleans contracts and generated
code in a separate runtime, but this is **not** a request to support that dispatcher pipeline or
its semantics.

## The exact gap

`IGrainActivator.CreateInstance(IGrainContext)` and `DefaultGrainActivator` are public. A normal
parameterless `Grain` constructor, however, obtains its context from Orleans' ambient
`RuntimeContext` before the derived constructor runs. Orleans' activation path balances
`RuntimeContext.SetExecutionContext` and `ResetExecutionContext` around synchronous grain
construction ([source]({{Orleans activation source URL}})). `RuntimeContext` is internal, so an
external activation owner cannot construct an unchanged ordinary `Grain` with that behavior using
public APIs alone.

Granville's stock-package integration confines this dependency to one startup-checked
`[UnsafeAccessorType]` shim ([inventory]({{fork-exit inventory URL}}),
[real activation site]({{Granville activation site URL}})). Its current site performs DI-driven
construction inside the set/reset pair. The tagged adoption proof must replace that exact path—not
only reproduce `try/finally` in an isolated fixture—before this question is posted
([adoption diff]({{Granville adoption diff URL}})).

## The authority cannot be hidden by the API shape

The earlier candidate accepted `IGrainActivator`. That was too broad: any implementation can call a
stored delegate and return an arbitrary object, making the helper a general synchronous ambient
scope in interface-shaped clothing.

Limiting the operation to `DefaultGrainActivator` narrows the activation policy Orleans would
support, but it does **not** remove ambient authority. A grain constructor can call services, read
the supplied context, touch its lifecycle or scheduler, or start child work. No public signature
can prove that an `IGrainContext` is unpublished, detect a live context passed from another thread,
or establish that the caller “owns” activation construction. Those are caller responsibilities,
not safety claims.

This leaves two honest outcomes:

1. Orleans intentionally supports this trusted-infrastructure primitive with the narrow contract
   below; or
2. Orleans exposes no new API, and external runtimes either impose an explicit constructor
   convention or keep a release-tested internal bridge.

I am not arguing that one external consumer makes outcome 1 necessary. I am asking whether this is
a boundary Orleans wants at all.

## Preferred candidate, if Orleans wants the boundary

The concrete shape I would bring to API review is a non-virtual operation on the existing concrete
activator:

```csharp
namespace Orleans.Runtime;

public class DefaultGrainActivator : IGrainActivator
{
    public object CreateInstanceWithAmbientContext(IGrainContext context);
}
```

Proposed owner: `Orleans.Runtime.dll` in the `Microsoft.Orleans.Runtime` package, alongside the
existing `DefaultGrainActivator` implementation
([source]({{DefaultGrainActivator source URL}})). The name is intentionally explicit about the
authority; this is not proposed as a general `IGrainActivator` extension.

| Concern | Proposed guarantee |
|---|---|
| Supported use | Trusted infrastructure performing external grain construction with Orleans' default activator. This is an advanced runtime primitive, not an application-grain API or a security boundary. |
| Configured type | The `DefaultGrainActivator` must have been configured for an `IGrainBase` implementation. The new operation fails before changing ambient state if that invariant is not met. |
| Argument | A null `context` throws `ArgumentNullException` before ambient state changes. |
| Existing ambient context | If the calling thread already has a non-null Orleans runtime context, the operation throws `InvalidOperationException` before changing it. Nested calls and calls from an active Orleans turn are therefore rejected, not merely discouraged. |
| Invocation | The operation installs exactly `context`, invokes the concrete activator's existing `CreateInstance(context)` path exactly once and synchronously on the calling thread, and returns that result unchanged. It does not accept or dispatch through a custom `IGrainActivator`. |
| Restoration and exceptions | The calling thread's previous null context is restored in a `finally` block. The constructor's original exception is then propagated without wrapping. |
| Threading and child work | The guarantee ends at restoration on the calling thread. Concurrent calls which begin on different context-free threads do not observe one another. Whether ambient context flows to child work is unspecified; callers and grain constructors must not depend on either flow or non-flow. The storage mechanism remains an implementation detail subject to those guarantees. |
| Context validity | The operation does not certify that `context` is unpublished, inactive, or owned by the caller. Passing a live, foreign, or concurrently used context is unsupported and can expose or mutate that context's services and runtime facilities. |
| Side effects | The operation itself performs no attachment, publication, lifecycle, scheduling, or disposal step. Constructor code is arbitrary and may call facilities exposed by the context; the API makes no contrary assurance. |
| Compatibility | Orleans' normal public-API policy applies to the signature. The behavioral promise is only the checked entry, invocation, and calling-thread restoration contract in this table. |

The non-null-entry check is an enforceable co-hosting guard: the method cannot temporarily replace
the context of an active Orleans turn. It does not make a context supplied from elsewhere safe, and
the proposal should be rejected if that remaining trusted-caller precondition is unacceptable.

## Alternatives and concrete trade-off

| Option | Granville consequence | Orleans consequence |
|---|---|---|
| Keep the startup-checked accessor | Existing ordinary grain classes remain unchanged; every Orleans update runs the binding canary. | No new contract or support cost. This is the default if the public authority is not justified. |
| Adopt an explicit constructor convention | For an ordinary `Grain`, each RPC grain adds an `IGrainContext`-aware constructor and explicitly calls the protected base constructor; Granville must supply that argument. Shared grain classes no longer activate unchanged in both runtimes. See the concrete migration sample. | No new API. `Grain<TState>` and any other ambient-context consumer need their own viable construction path; Granville does not use its unsupported persistence semantics to enlarge this request. |
| Add the default-activator operation above | The real activation site can preserve unchanged ordinary grains only if the tagged adoption diff proves DI selection, injected services, failures, lifecycle, and disposal remain equivalent. | One explicit constructor-time ambient capability plus the focused contract tests below. |
| Expose `RuntimeContext`, a scope, or an `IGrainActivator` wrapper | More flexible, but any callback can run under ambient context and scheduler/async semantics expand. | Rejected as broader than the demonstrated need. |

Representative ordinary Granville grains inherit `Grain`, use the implicit base constructor, and
also use DI constructors. The public-only fallback therefore requires source changes to those grain
classes and to Granville's activation factory; the exact diff is linked here:
[constructor-fallback sample]({{constructor-fallback sample URL}}). That is a real compatibility
cost for a shared grain library, but with one demonstrated consumer it may still be cheaper than a
permanent Orleans API. The draft does not claim otherwise.

## Proof and upstream test burden

The real-consumer adoption proof is linked above. A separate upstream-only proof is here:
[minimal upstream-style proof]({{upstream proof URL}}). Neither link may be replaced by a toy custom
activator.

I propose the following focused tests on every TFM already covered by Orleans CI:

| Test | Required observation |
|---|---|
| Ordinary `Grain` construction | Its implicit base constructor receives the exact supplied context. |
| `Grain<TState>` construction | Its parameterless base path can use the supplied context's observable lifecycle. This demonstrates a real constructor interaction; it is not represented as a side effect which the helper prevents. |
| Constructor DI | `DefaultGrainActivator` retains its existing constructor selection, facet, and activation-service behavior. |
| Exceptional construction | The calling thread is restored to a null context and the original exception escapes. |
| Active-context rejection | A call made with any existing ambient context fails before invoking the constructor or changing that context. |
| Concurrent construction | Calls started on separate context-free test threads cannot observe one another's context. |
| Invalid input/type | Null context and a non-grain configured type fail before ambient state changes. |
| Explicit authority | A constructor can observe and use the supplied context; the test and documentation do not misrepresent the operation as a sandbox. No assertion is made about child-work flow. |

The tagged Granville proof must additionally exercise the production DI construction path,
ordinary grain methods which consume `GrainContext`/`GrainFactory`, activation failure, lifecycle,
and deactivation/disposal. If those require another new Orleans surface, the one-method proposal is
incomplete and should not be posted. Granville deliberately does not support Orleans persistence,
so it cannot supply a genuine production `Grain<TState>` consumer case; that interaction belongs in
the upstream proof because the proposed default activator does not exclude the type.

Changes to ambient-context handling or `DefaultGrainActivator` construction would have to keep the
upstream tests green. Code generation, reference activation, serialization, networking, scheduling,
and Granville's lifecycle implementation remain outside this contract. Constructor interactions
with the supplied public `IGrainContext`, however, are part of the risk of this API and cannot be
classified away as transport bugs.

I am not requesting a new trimming or NativeAOT guarantee. The candidate should work only in the
TFMs and deployment modes where Orleans already supports the configured `DefaultGrainActivator` and
grain type. If Orleans has an established experimental-API convention, I would be comfortable using
it; otherwise I prefer no API over inventing a special weaker compatibility tier.

## Evidence and maintenance offer

Before posting, the motivating implementation must be Granville.Rpc `{{Granville version}}`
against stock Microsoft.Orleans `{{Orleans version}}`, represented by one matching source tag,
package, minimal sample, adoption diff, and green release-canary run
([release canary]({{release-canary CI URL}})). Until those links resolve, this is a proposed
evidence package, not a completed public integration claim.

I, `{{maintainer handle}}`, would contribute:

- the API proposal and implementation in `Microsoft.Orleans.Runtime`;
- the focused upstream contract tests above;
- advanced-API documentation which states the ambient authority and unsupported misuse plainly;
  and
- review and minimal reproductions for regressions found by Granville's release canary.

The upstream tests should live in dotnet/orleans and run in its ordinary CI. Granville owns its
external canary, transport, scheduler, activation directory, and user support. I am not asking the
Orleans team for a Granville SLA, and I cannot offer an SLA on behalf of Orleans. Orleans retains
normal repository governance, including declining or reshaping the proposal.

## Explicit non-goals

This question does **not** ask Orleans to:

- support or document Granville's dispatcher, UDP transport, wire format, DI layout, scheduler,
  lifecycle, reconnection, security, or release cadence;
- bless Granville's invocation/reference/serializer composition as an external-runtime SPI;
- expose `RuntimeContext`, a general ambient setter/scope, a wrapper for arbitrary
  `IGrainActivator` implementations, `ActivationData`, the silo catalog, or scheduler internals;
- authenticate callers or certify that a supplied `IGrainContext` is unpublished or safe;
- guarantee that constructor code cannot use context services, lifecycle, scheduling, or child
  work—the opposite is explicitly part of the authority under discussion;
- add a generated-proxy helper or preserve generated constructor/type shapes;
- provide compatibility beyond the exact candidate contract and Orleans' existing public-API
  policy; or
- backport the operation to older Orleans releases.

## Appendix: what breaks without the candidate

| Candidate | What breaks without it | Current fallback |
|---|---|---|
| `DefaultGrainActivator.CreateInstanceWithAmbientContext(IGrainContext)` with the checks and calling-thread restoration above | An external activation owner cannot construct an unchanged ordinary parameterless `Grain` with its context using public APIs alone. This is a compatibility gap for shared grain classes, not a failure of Granville's transport. | Granville keeps its startup-checked accessor and per-release canary, or adopts the explicit constructor convention demonstrated in the linked sample. |

Is the default-activator-only operation an acceptable trusted-infrastructure boundary despite the
constructor-time ambient authority stated above, or is “no public API; keep the bridge or change
constructors” the preferred answer? I would also appreciate guidance on any safer existing public
construction path I have missed.
