Fix commits: bdb7276ee..bdb7276ee

# WP3.4–3.5 documentation fact-check — round 2

## Scope and method

The round-1 report identifies `dd78a16e1..dd78a16e1` as the fix range. `git log --oneline`
confirms that range and shows the expected preceding review commit (`16337365c`) and the
subsequent fix-pass closure commit (`2f355d4c5`). I independently reviewed every current claim in
the four files changed by `dd78a16e1`:

- `granville/README.md`
- `src/Rpc/README.md`
- `src/Rpc/docs/security/README.md`
- `src/Rpc/docs/security/PSK-SECURITY-GUIDE.md`

I verified the round-1 dispositions as well as the rest of those documents against the current
source and samples. I ran:

- `dotnet test test/Rpc/Orleans.Rpc.Security.Tests/Orleans.Rpc.Security.Tests.csproj --no-restore`:
  **12 passed**.
- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore --filter
  "FullyQualifiedName~RufflesNotSupportedTests|FullyQualifiedName~AuthorizationDenialDeliveryModeTests|FullyQualifiedName~ObserverTests"`:
  **36 passed**.

Both commands rebuilt the relevant projects and completed successfully, with pre-existing nullable
warnings. The tests do not exercise an encrypted end-to-end PSK exchange or the documentation
snippets below.

## Round-1 dispositions

All three original dispositions hold:

1. **Ruffles/security-status correction — verified.** `RufflesExtensions.cs:37-50` still makes
   both `UseRuffles()` overloads throw `NotSupportedException`; the two
   `RufflesNotSupportedTests` are included in the 36 passing tests. `SecurityExtensions.cs:45-239`
   provides the documented `UsePskEncryption`/`UseNoSecurity` registrations and
   `RpcAuthorizationExtensions.cs:16-112` provides the documented authorization registrations.
   The corrected overview no longer represents Ruffles as a usable transport or authorization as
   absent.
2. **Additional non-public Orleans coupling disclosure — verified.**
   `RpcGrainReferenceActivatorProvider.cs:123-135` and
   `RpcServerGrainReferences.cs:385-397` still locate non-public generated-proxy constructors and
   emit `DynamicMethod` activators. `OrleansInternals.cs:12-89` remains the net10
   `[UnsafeAccessorType]` bridge. `granville/README.md` accurately discloses both forms of
   coupling; it no longer implies that the accessor bridge is the sole non-public integration.
3. **Publication-readiness wording — verified.** `src/Rpc/Directory.Build.props:7-23` contains
   version `10.2.1.2`, repository/license/tag metadata, and embeds `PACKAGE-README.md` as
   `README.md`. `granville/scripts/publish.ps1` requires an API key unless `-WhatIf` is used and
   invokes `dotnet nuget push` only inside `ShouldProcess`; `build.ps1` and `bootstrap.ps1` invoke
   `pack.ps1`, not `publish.ps1`. The corrected wording accurately limits itself to repository
   metadata/tooling and a maintainer's explicit inspection/publish action.

## Findings

### High — PSK documentation claims transport protection that the server does not enforce — disposition: fixed

`src/Rpc/docs/security/README.md` calls `UsePskEncryption()` “For production use,” and
`PSK-SECURITY-GUIDE.md` says that PSK “protects all UDP traffic between clients and servers” and
describes all traffic after the handshake as encrypted. That is only true for a peer which actually
performs the PSK handshake. It is not an enforcement guarantee of the configured server.

`PskEncryptedTransport.cs:41-45` defines pass-through connections. Its receive path marks an
initial non-PSK message (or unexpected handshake message) as pass-through and forwards it without
PSK processing at lines 174-260. The maintained Shooter ActionServer configuration documents the
same behavior at `granville/samples/Rpc/Shooter.ActionServer/Program.cs:401-406`: its PSK wrapper
passes through non-PSK traffic. Thus a reader can reasonably configure `UsePskEncryption()` from
the guide believing it rejects plaintext, while the server accepts it unless the application adds
an independent control.

The surrounding overview correctly says broader hardening is not provided, but that does not cure
the contradictory “all UDP traffic”/“for production use” wording. This remains a user-actionable
security documentation issue. It needs either enforcement in the package or prominent wording that
PSK encrypts only negotiated PSK sessions and that an application must reject plaintext when that
is required. No test in the executed suites proves encrypted-only server behavior; the source
proves the opposite.

Disposition: **Fixed** in `bdb7276ee`. `src/Rpc/docs/security/README.md` and
`PSK-SECURITY-GUIDE.md` now say that PSK encrypts only connections which complete the handshake,
explicitly document the current non-PSK pass-through behavior, and state that `UsePskEncryption()`
does not enforce encrypted-only admission. The guide no longer presents that setting as a blanket
production guarantee. Encrypted-only enforcement remains a separate security implementation item;
the docs now make that boundary explicit rather than implying it is already provided.

### Medium — the PSK guide's public configuration table is stale — disposition: fixed

At `PSK-SECURITY-GUIDE.md:325`, the guide documents a `TimeSpan HandshakeTimeout` with a
ten-second default. The public `DtlsPskOptions` type instead exposes
`int HandshakeTimeoutMs` at `Configuration/DtlsPskOptions.cs:33-38`, with a default of 5000
milliseconds. `PskEncryptedTransport.cs:509-512` consumes that `HandshakeTimeoutMs` value.

This is a copy/paste API error: the documented property does not exist, its type is wrong, and the
documented default is double the actual one.

Disposition: **Fixed** in `bdb7276ee`. The table now documents the public
`HandshakeTimeoutMs` `int` property and its 5000-millisecond default, matching
`DtlsPskOptions.cs` and the transport's `TimeSpan.FromMilliseconds` use.

### Medium — the guide's claimed complete Shooter example is stale and contains non-compiling advice — disposition: fixed

The guide labels its long sequence “Complete Example: Shooter Game Integration,” but its own
snippets are inconsistent. At line 137 it declares
`CreateSessionRequest` as a positional record requiring `PlayerName`; at lines 220-224 it creates
that type with a parameterless object initializer. That snippet cannot compile against the type
declared earlier in the same guide.

The current Shooter type differs as well:
`granville/samples/Rpc/Shooter.Shared/GrainInterfaces/IPlayerSessionGrain.cs:66-84` declares a
parameterless record with required `init` properties, and the real registration endpoint at
`Shooter.Silo/Controllers/WorldController.cs:112-140` uses that shape. The guide's ActionServer
snippets instead build a temporary service provider to resolve `Orleans.IGrainFactory`, whereas the
maintained ActionServer uses the `ClusterSecurityService` holder and `PskLookupWithIdentity` at
`Shooter.ActionServer/Program.cs:401-425`. Those snippets are illustrative at best, not a complete
current Shooter integration.

The troubleshooting section has another unsupported API reference: it tells clients to handle
`RpcStatus.Unauthenticated` (`PSK-SECURITY-GUIDE.md:411-414`), but no `RpcStatus` or
`Unauthenticated` status type exists under `src/Rpc` (the authorization implementation returns an
`AuthorizationResult`, and denied integration tests assert an “Authorization denied” exception).

Disposition: **Fixed** in `bdb7276ee`. The section is now explicitly an illustrative integration
pattern rather than a complete current Shooter example. Its `CreateSessionRequest` declaration
matches the current parameterless required-property shape, the temporary service-provider advice
was removed in favor of an already-built host-owned lookup, and it links to the maintained
`ClusterSecurityServiceHolder`/`PskLookupWithIdentity` wiring. The troubleshooting text now points
to the actual client-visible authorization failure and does not present `RpcStatus.Unauthenticated`
as a package API.

## Claims that remain supported

Apart from the findings above, the changed documentation is supported by current source and/or the
executed tests:

- The package line (`10.2.1.2`), stock Orleans dependency (`10.2.1`), .NET 10 target, packaged
  README, and manual publication workflow are supported by `src/Rpc/Directory.Build.props`,
  `granville/Granville.Rpc.Dependencies.props`, and the release scripts cited above.
- The Ruffles fail-fast limitation is supported by `RufflesExtensions.cs` and the passing Ruffles
  tests. LiteNetLib remains the supported configured transport.
- AES-256-GCM, HMAC-SHA256 challenge responses, HKDF-SHA256 directional keys, 12-byte nonces
  (8-byte sequence plus 4 random bytes), and the stated encrypted-message layout match
  `PskSession.cs:84-240`. This is implementation evidence, not an independent cryptographic
  assessment.
- The host-supplied PSK lookup callbacks, `UseNoSecurity` warning, authorization services,
  attributes, role ordering, and custom filters match `DtlsPskOptions.cs`,
  `SecurityExtensions.cs`, and `RpcAuthorizationExtensions.cs`. The security and authorization
  test commands above provide focused regression coverage for the authorization surface and
  Ruffles limitation.
- The revised non-public-Orleans-coupling and publication-readiness disclosures are accurate as
  described in the disposition verification.
- The security overview and PSK guide now qualify negotiated-session encryption, disclose
  non-PSK pass-through and the absence of encrypted-only admission, document the actual timeout
  option, and avoid presenting the illustrative Shooter snippets or `RpcStatus` name as current
  package APIs.

## Conclusion

The three round-1 fixes are valid. The round-2 security overstatement and two stale/copy-paste
PSK-guide defects are fixed in the documentation-only pass above. The package behavior was not
changed: encrypted-only admission remains outside the current implementation and is now disclosed
as such. Focused security and RPC regression tests remain the verification evidence; neither suite
is a documentation-snippet or encrypted-only-admission test.

## Stage 6 final verification — passed

I independently rechecked every disposition and every claim changed by `bdb7276ee` against the
current source, samples, scripts, and a freshly generated package set. All dispositions hold:

- The PSK overview and guide now accurately limit encryption to PSK sessions which complete the
  handshake, and accurately disclose the pass-through paths in
  `PskEncryptedTransport.ProcessReceivedDataAsync`; neither claims encrypted-only admission.
- The revised illustrative Shooter snippets match the current required-property
  `CreateSessionRequest` shape and point to the maintained
  `ClusterSecurityServiceHolder`/`PskLookupWithIdentity` wiring. The timeout table matches public
  `DtlsPskOptions.HandshakeTimeoutMs` (`int`, default `5000`) and its
  `TimeSpan.FromMilliseconds` use. `RpcStatus.Unauthenticated` is not present in the source.
- The earlier Ruffles, authorization, non-public Orleans-coupling, package-metadata, and
  publication-readiness dispositions remain supported by the cited implementation.

`pwsh granville/scripts/pack.ps1 -OutputPath /tmp/wp345-final-pack` completed successfully and
validated seven `Granville.Rpc.*.10.2.1.2` archives. Direct archive inspection confirmed one
`lib/net10.0` DLL and `README.md` in each package, `README.md` nuspec metadata, and stock
`Microsoft.Orleans.* 10.2.1` dependencies where required; no `Granville.Orleans`, shim, or stock
suffix appeared. The pack emitted existing nullable warnings and NU1900 warnings because the
environment cannot write NuGet's vulnerability cache.

The only repository `dotnet nuget push` invocation is in `granville/scripts/publish.ps1` and is
reachable only through its `ShouldProcess` block. No build, bootstrap, CI, or other repository
script invokes it. With the complete temporary package set, `publish.ps1` without an API key
failed before a push, while `-WhatIf` reported all seven packages as “Would push.” A real push
therefore requires an explicit invocation of that separate script together with a supplied
`-ApiKey` or `NUGET_API_KEY`; no automated command path publishes packages.

Sequential regression verification passed: `Orleans.Rpc.Security.Tests` **12/12** and the focused
Ruffles/authorization/observer subset **36/36**. An initial parallel invocation caused a
workspace-local `GenerateDepsFile` lock on the shared SDK Debug output; its sequential retry
passed, so it is not a product-test failure.

Final result: **passed**. No fixes or publication were performed; the automated loop may proceed
to the required human closure/archive decision.
