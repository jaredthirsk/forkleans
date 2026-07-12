# WP2.4 / D7 — adversarial validation, round 1

## Scope and commits reviewed

I identified the stage commits from the recent path-limited history:

- `0a6322b35 feat(rpc): isolate Orleans DI registrations`
- `dd659f948 test(rpc): cover keyed DI coexistence`
- `792ab79f0 docs(rpc): document explicit standalone DI mode`

The review covered the keyed-only normal registration, explicit standalone aliases, typed accessors,
registration-state tracking, client/server startup validators, activation service-provider wrapper,
and the shipped `DiCoexistenceTests`.

## Adversarial coverage added

Added to `test/Rpc/Orleans.Rpc.Tests/DiCoexistenceTests.cs`:

1. `RepeatedNormalRpcRegistration_RemainsKeyedAndDoesNotDuplicateDefaults` calls the normal RPC
   client registration twice and verifies that defaults are not duplicated, no unkeyed
   `IGrainFactory` alias appears, and the keyed RPC manifest remains available.
2. `StandaloneServerWithOrleansRegistration_FailsFastAtStartup` composes explicit standalone RPC
   server registration with a later unkeyed Orleans manifest registration, starts the host, and
   verifies the server-side startup diagnostic and migration guidance.

This supplements the implementer's client-side ambiguous-registration test and the existing client
registration-order matrix with server-side ambiguity and duplicate-registration coverage.

## Findings ranked by severity

### M-1 — The requested RPC test gate is not fully green, but the failures are outside D7

`Orleans.Rpc.Tests` completed with 157 passed, 2 failed, and 1 skipped. The two failures were:

- `Granville.Rpc.Tests.ReconnectionTests.Exhausted_Attempts_Transition_To_Failed_And_Clean_Up`
- `Granville.Rpc.Tests.ReconnectionAdversarialTests.Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces`

Both timed out after observing only `Connected->Reconnecting`; the captured event sequence then
ended at `Reconnecting->Closed`, not the expected failed/cleanup transition. The first failure was
rerun in isolation and reproduced with the same event sequence. These tests exercise reconnection
state handling, not DI ownership, and the D7 diff only changes their setup to the explicit
standalone API. I found no evidence that either failure is caused by keyed registration. They remain
a validation-gate finding and should be tracked separately from D7 rather than treated as a D7
defect.

### L-1 — The default full-solution build is blocked by existing NuGet audit warnings-as-errors

`dotnet build Orleans.sln` failed during restore because existing packages produce NU1902/NU1903
advisories treated as errors, including MessagePack 2.5.187, KubernetesClient 15.0.1, and
OpenTelemetry.Exporter.OpenTelemetryProtocol 1.9.0. No D7 source compilation error was reported.

As a verification-only workaround, I restored with `-p:TreatWarningsAsErrors=false
-p:WarningsAsErrors=` and built serially with `dotnet build Orleans.sln --no-restore -m:1`.
That build succeeded with the same 35 advisories as warnings. No repository dependency or warning
policy was changed.

## Required D7 behavior checks

### Startup diagnostic on ambiguity

Confirmed. The shipped client test
`StandaloneModeWithOrleansRegistration_FailsFastAtStartup` passed and observed:

`Ambiguous RPC/Orleans service registration for 'Orleans.Runtime.IClusterManifestProvider'`

It also verified that the message names `UseOrleansRpcClientStandalone`, recommends
`GetRequiredRpcService`, and points users toward keyed registration/separate containers.

The new server test passed and observed the corresponding server diagnostic during
`RpcServerHostedService.StartAsync`, before the RPC server lifecycle starts. This closes the
server-side coverage gap in the shipped tests.

### No false positives on supported configurations

All passed:

- Orleans registration followed by normal RPC: unkeyed Orleans manifest remains selected and the
  keyed RPC manifest resolves independently.
- Normal RPC followed by Orleans registration: the same result, independent of order.
- Explicit standalone RPC without Orleans: unkeyed and keyed grain factories resolve to the same
  RPC implementation, both when standalone mode is selected as part of initial setup and when it is
  selected after normal RPC defaults have already been added.

The new repeated-normal-registration case also passed and did not install an unkeyed alias or
duplicate keyed defaults.

## Verification commands and outcomes

- `dotnet build Orleans.sln`: failed at restore on existing NU1902/NU1903 warnings-as-errors.
- `dotnet restore Orleans.sln -p:TreatWarningsAsErrors=false -p:WarningsAsErrors=`: passed; existing
  advisories were emitted as warnings.
- `dotnet build Orleans.sln --no-restore -m:1`: passed, 35 existing advisory warnings, 0 errors.
- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore --filter
  FullyQualifiedName~DiCoexistenceTests`: passed, 7/7.
- `dotnet test test/Rpc/Orleans.Rpc.Security.Tests/Orleans.Rpc.Security.Tests.csproj --no-restore`:
  passed, 12/12.
- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore -m:1`: 157 passed,
  2 failed, 1 skipped, 160 total; the two failures are M-1 above.

## Overall disposition

No confirmed D7 implementation defect was found. Normal keyed registration is order-independent in
the reviewed shapes, explicit standalone aliases are detected as ambiguous on both client and
server startup, and the supported order cases do not false-positive. The stage is not a completely
green repository validation because of the two reconnection failures and the default NuGet audit
gate described above.
