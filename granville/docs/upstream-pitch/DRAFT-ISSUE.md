# Drafting notes — remove before posting

This is a local draft only. Do not post it without a human edit.

- Replace `{{Granville NuGet URL}}`, `{{Granville source commit URL}}`,
  `{{fork-exit inventory URL}}`, and `{{Granville version}}` with public, immutable links. On
  2026-07-13 the repository still described
  NuGet publication as a human-gated future action, and the NuGet flat-container endpoints for
  `Granville.Rpc.Client`, `Granville.Rpc.Server`, and `Granville.Rpc.Abstractions` returned 404.
  Calling the package “published” before those links resolve would be inaccurate.
- Push the current fork-exit implementation before linking it. The public repository's default branch
  did not yet contain the local `orleans-10-upgrade` work when this draft was written.
- Recheck the status and scope of dotnet/orleans
  [#10074](https://github.com/dotnet/orleans/pull/10074) before posting and adjust the related-work
  paragraph if it has moved or changed.

---

# Proposal: a small supported extensibility surface for alternate grain-call dispatchers

Hello Orleans maintainers,

Would you be open to defining a small, advanced extensibility surface for infrastructure packages
which reuse Orleans contracts, generated proxies/invokables, and serialization, but dispatch calls
through a runtime other than the Orleans cluster messaging path?

I maintain **Granville.Rpc** ({{Granville NuGet URL}}, {{Granville source commit URL}}), a community
package which is the motivating implementation. It dispatches Orleans-generated calls over a
separate client/server UDP runtime. I am not proposing that Orleans adopt that runtime, its wire
protocol, or its semantics. My narrower request is to bless and stabilize the transport-neutral seam
which Granville is already using, and to close two small gaps which still require unsupported access.

I realize that making an API public is much easier than supporting it. The intent here is to find the
smallest boundary which is useful and testable, not to ask for broad access to Orleans internals. I am
happy to change the proposed shapes or reduce the request further based on maintainer feedback.

## The transport-neutral seam

The useful boundary is the generated invocation, not an Orleans network frame:

```text
generated proxy
    -> IGrainReferenceRuntime receives IInvokable
    -> an extension serializes and transports that invokable using its own framing
    -> the receiving runtime deserializes IInvokable
    -> IInvokable.SetTarget(ITargetHolder)
    -> IInvokable.Invoke()
```

That permits an alternate dispatcher to preserve Orleans' generated method identity, typed
arguments, response/exception representation, and serializer support without depending on Orleans'
internal `Message`, gateway, placement, or connection pipeline.

Granville originally rebuilt Orleans assemblies solely to obtain `InternalsVisibleTo` access. We
later compiled its complete integration against stock Orleans 9.1.2 and 10.2.1 and inventoried every
accessibility failure. About 80% of the apparent internal dependency was copied Orleans composition
which could be deleted or reimplemented using public APIs. The current `{{Granville version}}`
implementation consumes stock `Microsoft.Orleans.*` 10.2.1 packages and has reduced the unsupported
remainder to:

1. three operations on the internal `Orleans.Runtime.RuntimeContext` type, reached through one
   startup-checked `[UnsafeAccessorType]` shim; and
2. construction of internal generated proxy types through their implementation-defined
   `(GrainReferenceShared, IdSpan)` constructor contract, duplicated with
   reflection/`DynamicMethod` on the client and server.

The full inventory, probe matrix, and per-API dispositions are available in the
[fork-exit spike]({{fork-exit inventory URL}}). In particular, this proposal does **not** ask to expose the old
`IRuntimeClient`, `MessageFactory`, internal `GrainFactory`, copied DI defaults, mapping cache, or
internal async-enumerable implementation. Those dependencies disappeared when Granville moved onto
public APIs. `CodecProvider` and `SerializerSessionPool`, which were also named in the early
inventory, are already public and work for this use case without a new API.

That result is why I am asking to **stabilize an existing seam**, not to expose the original internal
inventory wholesale.

## Smallest proposed surface

The names and placement below are suggestions. The important part is the behavior and compatibility
boundary.

| API or API group | Current status | Why an alternate dispatcher needs it | Requested treatment |
|---|---|---|---|
| `IGrainReferenceRuntime`; `IInvokable`; `ITargetHolder`; `Response`; `InvokeMethodOptions` | Public today. `IGrainReferenceRuntime` is documented as not intended for direct user-code use. | This is the call hand-off: generated proxies produce a typed, serializable invokable, and the receiving runtime targets and invokes it. It avoids a second code generator, reflection dispatch, and independent method identifiers. | Document this combination as an advanced infrastructure SPI and cover the generated-proxy → custom-runtime → invokable path with a compatibility test. |
| `GrainReferenceShared`; the protected `GrainReference(GrainReferenceShared, IdSpan)` constructor; `GrainReferenceActivator`; `IGrainReferenceActivatorProvider`; `IGrainReferenceActivator` | Public today, but not documented as one supported extension scenario. | These types bind a grain identity and generated proxy to a custom `IGrainReferenceRuntime`, while allowing a separate keyed activator in a process which also hosts normal Orleans services. | Bless the existing composition as part of the same advanced SPI. No new behavior is requested. |
| `TypeManifestOptions.InterfaceProxies`; `GrainInterfaceTypeResolver`; `GrainInterfaceTypeToGrainTypeResolver`; `GrainPropertiesResolver` | Public today. | They let an extension consume Orleans' generated metadata instead of scanning assemblies or reproducing code-generator naming conventions. | Document the supported metadata-discovery path, or point extensions to an existing narrower façade if this is not the intended one. |
| A generated-proxy activation helper, for example `IGrainReferenceProxyActivator.CreateReference(Type proxyType, GrainReferenceShared shared, GrainId grainId)` | Missing. Orleans' own proxy lookup/activator implementation and the generated proxy types are internal. | A custom public `IGrainReferenceActivatorProvider` can select a proxy `Type` but cannot instantiate it through a supported API. Today Granville duplicates Orleans' `DynamicMethod` implementation and relies on the generated `(GrainReferenceShared, IdSpan)` constructor shape. | Add one Orleans-owned helper which validates and constructs a generated proxy. Exact naming and whether it accepts a `Type` or interface metadata are open for discussion. |
| A balanced ambient-context scope, for example `GrainContextScope.Enter(IGrainContext)` returning a disposable restore token | Missing. `IGrainContextAccessor` is read-only and `RuntimeContext` is internal. | A normal parameterless `Grain` constructor reads the ambient context before the derived constructor runs. An alternate activation runtime therefore cannot create ordinary user grain classes with the correct context using public APIs alone. | Expose a deliberately advanced, nestable enter/restore operation. A scope API is preferable to a public mutable setter because it makes restoration explicit and testable. |

The existing public Orleans serializer APIs already carry generated invokables and responses, so I
am not requesting a new serialization abstraction or a standardized wire format.

For concreteness, the two missing operations could have semantics similar to the following, although
I would defer to the project's naming and allocation conventions:

```csharp
public interface IGrainReferenceProxyActivator
{
    GrainReference CreateReference(
        Type proxyType,
        GrainReferenceShared shared,
        GrainId grainId);
}

public static class GrainContextScope
{
    public static Scope Enter(IGrainContext context);

    public readonly struct Scope : IDisposable
    {
        public void Dispose(); // restores the previously active context
    }
}
```

The context operation would be an infrastructure primitive, not permission to bypass Orleans'
scheduler invariants inside a normal silo. An alternate runtime would remain responsible for its own
turn scheduling, lifecycle, and correct balanced use of the scope.

## Explicit non-goals

This proposal would not ask Orleans to:

- adopt or support Granville.Rpc, UDP, LiteNetLib, or any third-party transport;
- standardize a packet format, handshake, reliability mode, reconnection policy, or security model;
- make `Message`, `IRuntimeClient`, `IInternalClusterClient`, `GrainFactory`, or the built-in
  messaging/runtime implementations public;
- support an alternate runtime's activation, placement, persistence, clustering, or scheduling
  semantics;
- preserve every low-level implementation detail indefinitely or backport the surface to old Orleans
  releases; or
- diagnose bugs in an extension until they reproduce against the small upstream contract tests.

This is also not a request to replace Orleans' client-to-silo or silo-to-silo transport. An extension
may use a completely separate dispatcher and may carry no Orleans `Message` objects at all.

## Keeping the support cost bounded

If the concept is acceptable, I would propose treating this as an explicitly advanced API surface:

- keep the compatibility boundary to the API groups above and the two helper semantics;
- add a small end-to-end contract test using a trivial custom `IGrainReferenceRuntime`, rather than
  committing Orleans to Granville's implementation;
- allow changes on normal Orleans major-version boundaries, with the same policy as other public
  infrastructure APIs; and
- document that an extension owns its transport, framing, scheduler, operational support, and
  release cadence.

Granville already runs a release canary against each Orleans dependency update. I would continue to
maintain that adapter, test previews, report regressions with minimal reproductions, and update the
community package when Orleans changes. I would not expect the Orleans team to maintain Granville or
to preserve behavior which was never included in the agreed contract.

## Contribution offer

If maintainers agree with the direction, I am willing to contribute and maintain the upstream work:

1. an API proposal using the names and assembly placement you prefer;
2. the generated-proxy activation helper;
3. the balanced ambient-context scope;
4. contract tests proving a generated proxy can dispatch an `IInvokable` through a custom runtime
   and that nested context scopes restore correctly; and
5. focused advanced-extensibility documentation, including the non-goals above.

I would start with the tests and smallest implementation, and would not expect a PR to be merged
without prior agreement on the support boundary.

## Related networking work

I noticed [#10074](https://github.com/dotnet/orleans/pull/10074), which introduces message-oriented
networking transports for the normal Orleans connection path. My understanding is that this request
is one layer above and is orthogonal: it starts where a generated proxy hands an `IInvokable` to a
dispatcher, and it does not require carrying an Orleans `Message`. If #10074 is intended to cover
this scenario as well, I would appreciate guidance on how an external dispatcher should use it.

Would this be a reasonable supported boundary? If not, which part would you remove or reshape before
any implementation work?

## Appendix: failure mode without each requested API

| Requested API or guarantee | What breaks without it |
|---|---|
| Supported `IGrainReferenceRuntime` + `IInvokable` dispatch contract | An extension must replace Orleans code generation with its own proxy/method-ID system or depend on a public API which explicitly disclaims direct use. Either choice loses the stable generated invocation boundary. |
| Supported reference-binding/activator composition | Generated and untyped references cannot be reliably bound to the alternate runtime, and co-hosting with an Orleans client becomes dependent on replacing unkeyed services or copying internal DI composition. |
| Supported generated-metadata discovery | The extension must scan assemblies and infer proxy/interface relationships from generated type shapes or names, which are implementation details and fail poorly under trimming or code-generator changes. |
| Generated-proxy activation helper | A public activator provider still has to construct an internal generated type using reflection/`DynamicMethod`; changes to the generated type or constructor shape become runtime failures and NativeAOT/trimming compatibility remains unnecessarily difficult. |
| Balanced ambient grain-context scope | Ordinary grain classes with an implicit parameterless constructor are created without their `IGrainContext`; the extension must use `UnsafeAccessor`, require every user grain to follow a special constructor convention, or give up Orleans' `Grain` base-class behavior. |
