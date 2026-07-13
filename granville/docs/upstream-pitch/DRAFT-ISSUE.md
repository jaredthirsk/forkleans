# Drafting notes — remove before posting

This is a local draft only. Do not post it without a human edit.

The round-one red-team review deliberately changed the shape of the request. This draft asks for
one construction-only helper. It no longer asks Orleans to bless a generated-invocation pipeline,
make a generated-proxy factory public, or expose a general ambient-context scope.

Treat all of the following as hard pre-post gates:

- Replace `{{Granville NuGet URL}}`, `{{Granville source tag URL}}`,
  `{{fork-exit inventory URL}}`, `{{HelloRpc URL}}`, `{{release-canary CI URL}}`,
  `{{Granville activation workaround URL}}`, `{{Orleans activation source URL}}`,
  `{{upstream proof URL}}`, `{{Granville version}}`, `{{Orleans version}}`, and
  `{{maintainer handle}}` with public, immutable links or values.
- Verify that the prerelease package resolves, its repository metadata points to the same immutable
  source tag, and that tag contains the inventory, HelloRpc, semantic-differences documentation,
  activation workaround, and release-canary workflow named below.
- Publish a green CI run for the tagged commit. It must run the fork-exit binding canary, the RPC
  tests, and HelloRpc against the package graph represented by the tag. A local script or a promise
  to add CI is not evidence.
- Publish the minimal upstream-style proof linked as `{{upstream proof URL}}`. It must exercise only
  `IGrainActivator`, `IGrainContext`, and the proposed helper—not Granville transport, DI, or
  scheduling code.
- Confirm the current assembly/package location of `IGrainActivator` and the internal activation
  sequence against the Orleans version being discussed. This draft proposes
  `Orleans.Runtime.dll` / `Microsoft.Orleans.Runtime` because that is where the activation contract
  currently lives.
- Re-run the proof and canary immediately before posting. If any gate is still a placeholder, leave
  this as a local draft.

---

# Proposal: expose a construction-only grain-activation helper

Hello Orleans maintainers,

Would you consider exposing one narrowly scoped operation which invokes an `IGrainActivator` while
the supplied `IGrainContext` is installed as the ambient construction context, then always restores
the previous context before returning?

I maintain **Granville.Rpc** ([prerelease]({{Granville NuGet URL}}),
[source tag]({{Granville source tag URL}}), [minimal sample]({{HelloRpc URL}})). It is the only
demonstrated external consumer behind this request. Granville uses Orleans contracts and generated
code in a separate client/server runtime, but this is **not** a request to support that dispatcher
pipeline or its semantics. If one consumer is not sufficient reason to add even the helper below,
continuing to carry the local accessor bridge is a reasonable answer.

## The exact gap

`IGrainActivator.CreateInstance(IGrainContext)` and `DefaultGrainActivator` are public. A normal
parameterless `Grain` constructor, however, obtains its context from Orleans' ambient
`RuntimeContext` before the derived constructor runs. Orleans' own activation path balances
`RuntimeContext.SetExecutionContext` and `ResetExecutionContext` around the synchronous
`IGrainActivator.CreateInstance` call
([source]({{Orleans activation source URL}})). `RuntimeContext` is internal, so an external
activation owner cannot perform that same bounded operation using public APIs.

Granville's completed stock-package migration found this construction step to be its one
irreducible internal dependency ([inventory]({{fork-exit inventory URL}})). It currently reaches the
three internal `RuntimeContext` operations through one startup-checked `[UnsafeAccessorType]` shim
([source]({{Granville activation workaround URL}})). Without that access, an external runtime must
either require a Granville-specific grain-constructor convention or instantiate ordinary
`Grain` subclasses without the context their base constructor expects.

## Proposed API and contract

This is the concrete shape I would put in an API proposal:

```csharp
namespace Orleans.Runtime;

public static class GrainActivation
{
    public static object CreateInstance(
        IGrainActivator activator,
        IGrainContext context);
}
```

Proposed owner: `Orleans.Runtime.dll` in the `Microsoft.Orleans.Runtime` package, next to
`IGrainActivator` and `DefaultGrainActivator`.

The requested behavioral contract is deliberately smaller than the behavior of
`RuntimeContext`:

| Concern | Proposed guarantee |
|---|---|
| Supported caller | Infrastructure which owns activation construction. This is not an application-grain API and does not attach an instance to a silo catalog. |
| Arguments | Null `activator` or `context` throws `ArgumentNullException` before changing ambient state. Context lifecycle validity remains the activation owner's responsibility because `IGrainContext` has no universal public “disposed” state. |
| Invocation | The helper installs exactly `context`, calls `activator.CreateInstance(context)` exactly once and synchronously on the calling thread, and returns that call's result unchanged. |
| Restoration | The previously active context is restored in a `finally` block before the helper returns or propagates an exception. Nested calls are supported and restore in LIFO order. |
| Exceptions | The activator's original exception is propagated after restoration; the helper does not wrap it. |
| Threading and async | Concurrent calls on different threads do not observe one another's construction context. There is no promise that ambient context flows to queued child work, and no context remains installed for work performed after `CreateInstance` returns. The API contains no awaitable scope. |
| Lifetime | The call is valid only while constructing an unpublished activation. The helper does not schedule a turn, invoke lifecycle callbacks, set the grain instance on a context, publish an activation, or dispose anything. |
| Compatibility | The public signature follows Orleans' normal public-API policy. The behavioral promise is only the invocation/restoration contract in this table; the storage mechanism (`ThreadStatic`, `AsyncLocal`, or otherwise) is not public. |

A caller could misuse any public activator to construct an object outside a silo catalog. This
helper does not attempt caller authentication; instead, it contains the only new authority inside
one synchronous callback and exposes neither a setter nor a disposable context token.

## Why this shape

I considered these alternatives:

1. **Make `RuntimeContext` public or expose `Enter(IGrainContext)`.** Rejected. A general setter or
   scope creates unanswered await, child-work, out-of-order-disposal, and scheduler-misuse
   semantics. The requested use case needs none of that authority.
2. **Change `DefaultGrainActivator.CreateInstance` to install context itself.** Rejected as the
   preferred contract. It would change existing behavior and would not cover custom
   `IGrainActivator` implementations. A separate wrapper makes the boundary explicit and works for
   both default and custom activators.
3. **Require each `IGrainActivator` implementation to manage ambient context.** Rejected. It leaks
   an Orleans-internal mechanism into every implementation and makes balanced restoration harder
   to test centrally.
4. **Require external runtimes to use a special grain constructor.** This is Granville's available
   public-only fallback, but it means ordinary Orleans grain classes no longer activate unchanged.

The helper intentionally does not accept an arbitrary callback and does not return a scope. Those
omissions are the safety boundary.

## Upstream proof and test burden

A test-only proof using the proposed contract is available here:
[minimal upstream-style proof]({{upstream proof URL}}). It has no dependency on Granville.

I propose adding the following tests to the Orleans runtime test project and running them on every
TFM already covered by Orleans CI:

| Test | Required observation |
|---|---|
| Ordinary `Grain` construction | Its parameterless base constructor receives the exact supplied context. |
| Custom `IGrainActivator` | The activator is called once with the same context and its exact result is returned. |
| Exceptional construction | The prior context is restored and the original exception escapes. |
| Nested construction | Inner and outer contexts restore in LIFO order. |
| Concurrent construction | Two test threads cannot observe each other's context. |
| Null misuse | Both null cases fail before ambient state changes. |
| Boundary test | The helper does not invoke lifecycle, attach, schedule, publish, or dispose. |

These tests—not Granville's behavior—would define the contract. A change to ambient-context
handling, `IGrainActivator` invocation, or activation construction would have to keep them green.
Changes to code generation, reference activation, serialization, networking, or scheduling would
not be covered merely because Granville also uses those systems.

I am not requesting a new trimming or NativeAOT guarantee. The helper should work on the TFMs and
deployment modes where Orleans already supports the supplied `IGrainActivator` and grain type. If
Orleans has an established experimental-API convention, I would also be comfortable incubating the
helper under that convention; otherwise I would prefer the existing local bridge over inventing a
special weaker compatibility tier for this request.

## Evidence and maintenance offer

The motivating implementation is Granville.Rpc `{{Granville version}}` against stock
Microsoft.Orleans `{{Orleans version}}`. The source tag, package, minimal sample, documented semantic
differences, fork-exit inventory, and green release-canary run are linked above and here:
[release canary]({{release-canary CI URL}}). They are intended to make the single-consumer evidence
inspectable rather than asking maintainers to trust a local result.

I, `{{maintainer handle}}`, would contribute:

- the API proposal and implementation in `Microsoft.Orleans.Runtime`;
- the contract tests above;
- focused advanced-API documentation with the construction-only restriction; and
- review and minimal reproductions for regressions found by Granville's release canary.

The upstream tests should live in dotnet/orleans and run in its ordinary CI, so their continued
value does not depend on Granville's repository or release cadence. Granville owns its external
canary, transport, scheduler, activation directory, and user support. I am not asking the Orleans
team for a Granville SLA, and I cannot offer an SLA on behalf of Orleans; this is an offer to own
the contribution and respond to its narrow regression surface.

## Explicit non-goals

This request does **not** ask Orleans to:

- support or document Granville's dispatcher, UDP transport, wire format, DI layout, scheduler,
  lifecycle, reconnection, security, or release cadence;
- bless the composition of `IGrainReferenceRuntime`, `IInvokable`, `GrainReferenceShared`,
  metadata options, serializer services, or keyed DI as a joint external-runtime SPI;
- expose `RuntimeContext`, a general ambient-context setter/scope, `ActivationData`, the silo
  catalog, or scheduler internals;
- add a generated-proxy activation helper or promise generated constructor/type shapes;
- preserve interface-proxy, invokable, response, serializer-session, or reference-identity behavior
  under this helper's contract;
- provide source, binary, behavioral, trimming, AOT, or wire compatibility beyond the exact
  helper contract and Orleans' existing public-API policy; or
- backport the helper to older Orleans releases.

There is no transport-specific related-work claim in this revision: the proposed operation is only
about synchronous grain construction.

## Appendix: what breaks without the requested API

| Requested API | What breaks without it | Current fallback |
|---|---|---|
| `GrainActivation.CreateInstance(IGrainActivator, IGrainContext)` with the invocation/restoration contract above | An external activation owner cannot construct an ordinary parameterless `Grain` with its context using public APIs alone. It must impose a special constructor convention or construct a grain whose base context is absent. | Granville keeps its startup-checked `RuntimeContext` accessor and per-release canary. No proxy, serializer, transport, or scheduler API depends on this request. |

Would this construction-only operation be an acceptable public boundary? If not, I will continue
using the local accessor bridge; I would still appreciate guidance on whether there is a safer
existing public construction path I have missed.
