Fix commits: dd78a16e1..dd78a16e1

# WP3.4–3.5 documentation fact-check — round 1

## Scope and method

Reviewed the recent relevant commits identified with `git log --oneline`:

- `2cbd9c82c docs(rpc): curate alpha guidance and archive stale notes` — the six current
  user-facing READMEs/compatibility documents, `LIMITATIONS.md`, and the historical move.
- `bd35ff76e build(packaging): prepare Granville RPC alpha publication` and
  `587f6c683 fix(packaging): allow credential-free publish dry runs` — package metadata and
  README embedding/release tooling.
- `2b1a0f125 docs(prompts): close WP3.4-3.5` — stage context only.

I also reviewed the directly linked security overview and PSK guide because `src/Rpc/README.md`
presents the security overview as current user documentation. Historical documents were excluded
where they are explicitly labeled historical. Evidence below is either a source location or a
test. I ran these focused tests on this checkout:

- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-build --no-restore --filter "FullyQualifiedName~RufflesNotSupportedTests|FullyQualifiedName~DeliveryModeRoutingTests|FullyQualifiedName~DiCoexistenceTests"`: **13 passed**.
- The same command filtered to `ActivationSemanticsTests`: **11 passed**.

The first unfiltered test attempt and one large multi-class filter exited 0 after discovery but
printed no result summary, so they are not counted as passing-test evidence.

## Findings, ranked

### High — the linked security overview is stale and gives an invalid transport choice — disposition: fixed

`src/Rpc/README.md` links `docs/security/README.md` as the Security overview. That overview says
authorization is “Not Started,” rate limiting and input validation are not started, security is
only ~20% complete, and describes the transport decorator as wrapping “LiteNetLib/Ruffles.” Its
linked `PSK-SECURITY-GUIDE.md` tells users to configure `UseLiteNetLib() // or UseRuffles()` and
says `UseRuffles` is a valid prerequisite for PSK/`UseNoSecurity`.

This is a Phase-1-stale, user-actionable contradiction:

- `src/Rpc/Orleans.Rpc.Transport.Ruffles/RufflesExtensions.cs:37-50` makes both
  `UseRuffles()` overloads unconditionally throw `NotSupportedException`.
- `test/Rpc/Orleans.Rpc.Tests/RufflesNotSupportedTests.cs` is current regression coverage; both
  tests passed in this review.
- Authorization is implemented in `src/Rpc/Orleans.Rpc.Security/Authorization/` and exercised by
  `test/Rpc/Orleans.Rpc.Tests/ObserverTests.cs` and `StreamingTests.cs` (for example, the listed
  authorization-denial tests). Therefore the overview’s “Not Started” status is not supportable
  as a statement of the repository’s current capability.

Impact: a reader who follows the linked security documentation can select a transport that fails
at registration, and the status table understates implemented security behavior. This also fails
the requested alpha-honesty standard: an important limitation is contradicted rather than plainly
stated.

Disposition: **Fixed** in `dd78a16e1`. `src/Rpc/docs/security/README.md` now identifies PSK
encryption and RPC authorization as implemented, labels session/HTTP handling as application
integration, leaves rate limiting and input validation as unavailable, and says that Ruffles is
unsupported. `src/Rpc/docs/security/PSK-SECURITY-GUIDE.md` now uses LiteNetLib in its examples and
explicitly documents the `UseRuffles()` registration failure. The implementation evidence is
`src/Rpc/Orleans.Rpc.Security/Extensions/SecurityExtensions.cs:20-92` and
`src/Rpc/Orleans.Rpc.Security/Extensions/RpcAuthorizationExtensions.cs:16-112`; the failure is
regression-tested by `test/Rpc/Orleans.Rpc.Tests/RufflesNotSupportedTests.cs`.

### Medium — `granville/README.md` overstates the absence of non-public Orleans coupling — disposition: fixed

The Phase-2 status paragraph says RPC “moved ... onto public Orleans APIs wherever possible,
retained only the documented net10 `[UnsafeAccessorType]` bridge.” The narrow statement about
`UnsafeAccessorType` is true: `src/Rpc/Orleans.Rpc.Server/Runtime/OrleansInternals.cs:12-89` is
the only such accessor bridge and verifies its three bindings at startup. But read naturally as a
claim that this is the only remaining non-public Orleans integration, it is incomplete:

- `src/Rpc/Orleans.Rpc.Client/RpcGrainReferenceActivatorProvider.cs:123-135` reflects a
  non-public generated Orleans proxy constructor.
- `src/Rpc/Orleans.Rpc.Server/Runtime/RpcServerGrainReferences.cs:385-397` does the same on the
  server side.

Those locations use `BindingFlags.NonPublic` and `DynamicMethod` to instantiate generated proxy
types. The source provides implementation evidence, but no focused test in the two executed
filters specifically proves the future-version compatibility of those reflected constructors.
The paragraph should not be treated as a complete public-API-only claim without qualifying this
additional non-public constructor coupling.

Disposition: **Fixed** in `dd78a16e1`. `granville/README.md` now explicitly discloses both the
`[UnsafeAccessorType]` bridge and reflection-based generated-proxy construction on client and
server. The cited source locations remain the evidence:
`src/Rpc/Orleans.Rpc.Client/RpcGrainReferenceActivatorProvider.cs:123-135` and
`src/Rpc/Orleans.Rpc.Server/Runtime/RpcServerGrainReferences.cs:385-397`.

### Low — publication/readiness assertions require human/process evidence, not code or tests — disposition: fixed

`granville/README.md` says public-alpha preparation is complete and nuget.org still needs a human
API-key push; `src/Rpc/README.md` says packages are prepared for publication. Package structure is
backed by `src/Rpc/Directory.Build.props:7-23` (version `10.2.1.2`, packaged `README.md`) and
`granville/scripts/pack.ps1:112-113` (requires a declared and embedded README). Whether a human
has or has not published, and whether release preparation is “complete,” cannot be established
from repository code or a passing test. These claims were **unverifiable in this audit**; they were
not contradicted by local evidence.

Disposition: **Fixed** in `dd78a16e1`. `granville/README.md` and `src/Rpc/README.md` now state the
verifiable repository condition—package metadata and non-pushing publication tooling exist—and
make the maintainer's manual package inspection/API-key publication step explicit. The supporting
configuration is `src/Rpc/Directory.Build.props:7-23` and
`granville/scripts/pack.ps1:112-113`; the non-pushing command path is
`granville/scripts/publish.ps1`.

## Claim ledger

The following groups cover every capability claim in the reviewed current documents. “Source” is
adequate traceability where the behavior is direct; named tests are stronger evidence where they
were located (and the two executed groups are marked above).

| Documents / claim group | Evidence | Result |
|---|---|---|
| `granville/README.md`: separate `Granville.Rpc.*` runtime using stock `Microsoft.Orleans.*`; .NET 10 / Orleans 10.2.1 / version 10.2.1.2 | `src/Rpc/Directory.Build.props:7-23`; `granville/Granville.Rpc.Dependencies.props:5`; all RPC project files reference `Microsoft.Orleans.*` with `$(GranvilleRpcOrleansVersion)` | Supported |
| `granville/README.md`: generated-invokable dispatch, no ordinal table | `src/Rpc/Orleans.Rpc.Server/RpcConnection.cs:411-435`; `src/Rpc/docs/INVOKABLE-DISPATCH.md`; `test/Rpc/Orleans.Rpc.Tests/InvokableDispatchTests.cs`, `RpcRequestShapeTests.cs` | Supported |
| `granville/README.md` and `src/Rpc/README.md`: per-method Unreliable/Reliable/ReliableOrdered delivery | `src/Rpc/Orleans.Rpc.Sdk/RpcMethodAttribute.cs:9-49`; `src/Rpc/Orleans.Rpc.Abstractions/RpcDeliveryModeResolver.cs:11-22`; LiteNetLib mapper at `.../LiteNetLibDeliveryMethodMapper.cs:13-18`; `DeliveryModeRoutingTests.cs` (3 passed) | Supported |
| Same documents: same-endpoint reconnect; loss faults in-flight calls rather than replaying | `src/Rpc/Orleans.Rpc.Client/OutsideRpcClient.cs:1044-1265,1316-1348`; `ReconnectionTests.cs`, `ReconnectionAdversarialTests.cs`, `UdpDropReconnectionTests.cs` | Supported by source and focused test coverage exists; not rerun in this review |
| Same documents: serial activations, lifecycle, idle collection, concurrent `[Reentrant]`/`[AlwaysInterleave]` behavior | `src/Rpc/Orleans.Rpc.Server/SimpleRpcGrainContext.cs:20-31,168-311`; `RpcCatalog.cs:15-64`; `ActivationSemanticsTests.cs` (11 passed) | Supported |
| Same documents: pull-based async enumeration with batching/cancellation/heartbeats/orphan expiry | `src/Rpc/Orleans.Rpc.Server/RpcAsyncEnumerableGrainExtension.cs:12-40,79-`; `RpcServerOptions.cs:94-107`; `StreamingTests.cs` | Supported by source and focused test coverage exists; not rerun in this review |
| Same documents and HelloRpc: client-local observer callbacks | `src/Rpc/Orleans.Rpc.Client/RpcObserverDirectory.cs:47-113`; `RpcClusterClient.cs:171-177`; `ObserverTests.cs` | Supported by source and focused test coverage exists; not rerun in this review |
| Same documents: normal keyed DI (`"rpc"`), typed accessors, explicit standalone aliases, co-host conflict failure | `RpcServiceProviderExtensions.cs:17-26`; `DefaultRpcClientServices.cs:202-219`; `DefaultRpcServerServices.cs:224-241`; registration validators; `DiCoexistenceTests.cs` (8 passed) | Supported |
| README/package/limitations/sample claims that LiteNetLib works and Ruffles fails fast | `LiteNetLibExtensions.cs`; `RufflesExtensions.cs:18-50`; `RufflesNotSupportedTests.cs` (2 passed) | Supported |
| README/package/limitations claims that this is direct UDP RPC, not an Orleans cluster and lacks membership, placement, persistence, reminders, transactions, streams, and server-to-server messaging | Direct runtime architecture: `OutsideRpcClient.cs`, `RpcServer.cs`, `RpcCatalog.cs`; explicit unsupported exceptions in `RpcGrainRuntime.cs`, `RpcGrainFactory.cs`; no clustering/membership implementation under `src/Rpc` | Supported as scope/absence claim |
| `src/Rpc/docs/Differences-from-Orleans.md`: generated invokable carries identity/typed arguments and server targets/invokes it, rather than reflection/name or ordinal dispatch | `RpcConnection.cs:411-435`; `RpcMessageSerializer.cs:71-115`; `InvokableDispatchTests.cs`, `AdversarialDispatchTests.cs` | Supported |
| Differences/limitations: server-side factory cannot create client object references; `GrainCancellationToken`, timers, persistence, migration unsupported | `RpcGrainFactory.cs:61-66`; `GrainCancellationTokenNotSupportedCodec.cs:1-`; `RpcGrainRuntime.cs:62-67`; `ReferenceBindingTests.cs` | Supported |
| `granville/samples/HelloRpc/README.md`: runnable reliable/unreliable method, observer callback, keyed DI, clean shutdown, package references | `HelloRpc.Contracts/IHelloGrain.cs`; `HelloRpc.Server/Program.cs`; `HelloRpc.Client/Program.cs`; three sample `.csproj` files | Supported by source; bootstrap run not performed in this review |
| `granville/samples/Rpc/README.md`: Shooter composition and UDP action-server traffic, with Orleans/HTTP roles kept distinct | `granville/samples/Rpc/Shooter.ActionServer/Program.cs`; `Shooter.Client.Common/GranvilleRpcGameClientService.cs`; respective project files | Supported by source; gameplay/distribution claims are sample-level and not independently run |
| `src/Rpc/PACKAGE-README.md` is embedded as package `README.md` | `src/Rpc/Directory.Build.props:16,23`; `granville/scripts/pack.ps1:112-113` | Supported by packaging configuration; no nupkg inspection in this review |
| Security overview/PSK guide status and Ruffles instructions | Corrected in `dd78a16e1`; implementation and regression-test evidence cited in the High disposition | **Supported/current** |

## Phase-1 stale-claim check

The specific Phase-1 risk areas in the documents changed by `2cbd9c82c` are current: they now
describe generated-invokable dispatch instead of ordinal dispatch, actual per-method delivery,
same-endpoint reconnect with no in-flight replay, real activation lifecycle/collection, pull
streaming, and implemented observers. The pre-Phase-1 `Differences-from-Orleans.md` explicitly
said observers were planned; the current version correctly says they are supported. No stale claim
was found in those six curated documents in those categories.

The linked security documentation was the exception; `dd78a16e1` corrected its Ruffles instruction
and security status table to match the Phase-1 fail-fast behavior and current authorization code.

## Alpha-honesty conclusion

The six curated documents pass the alpha-honesty check: alpha status, non-cluster scope, semantic
differences (especially true concurrent reentrancy/interleaving), Ruffles non-support, recovery
limits, and security caveats appear near the front and/or in plainly labeled limitations sections.
They are not buried.

The linked security overview and PSK guide now pass the same alpha-honesty check: they disclose the
supported transport, fail-fast Ruffles behavior, implemented authorization, and the hardening areas
that remain outside the package.
