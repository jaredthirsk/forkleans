# Tasks — exit-orleans-fork

## 1. Probe (pre-work)
- [x] 1.1 Extend `granville/test/fork-exit-spike/` to reference `Microsoft.Orleans.Runtime` and
  probe `GrainVersionManifest.GetLocalVersion` + an accessor into `Orleans.Runtime.dll`;
  matrix green on net8.0/9.1.2, net10.0/9.1.2, net10.0/10.2.1; FORK-EXIT-SPIKE.md updated.

## 2. De-internalize P1 (on fork references, suite green after each)
- [x] 2.1 Own `RpcProxyProvider` built from `TypeManifestOptions.InterfaceProxies`; delete
  `OrleansRpcProviderAdapter`.
- [x] 2.2 Client `RpcGrainFactory : IGrainFactory` on public APIs; delete Orleans `GrainFactory`
  registrations and `IInternalGrainFactory` mappings; retype
  `OutsideRpcClient.InternalGrainFactory` to `IGrainFactory`.
- [x] 2.3 `RpcClusterClient` implements `IClusterClient` only (drop `IInternalClusterClient`,
  `GetSystemTarget`, internal casts).
- [x] 2.4 Delete `OutsideRpcRuntimeClient`, client `Runtime.RpcRuntimeClient`, server
  `RpcRuntimeClient`, and all `IRuntimeClient` registrations.
- [x] 2.5 `RpcGrainReferenceRuntime`: remove `reference.Runtime` checks and Orleans
  `GrainReferenceRuntime` fallback; fail-fast `Cast` for non-RPC interfaces.
- [x] 2.6 Server `RpcGrainFactory : IGrainFactory`; server reference activation without
  Orleans' internal providers/runtime (D-4).
- [x] 2.7 Own `RpcManifestProvider` (no `SiloManifestProvider` base) + own
  `RpcTypeNameGrainPropertiesProvider`, `RpcImplementedInterfaceProvider`, attribute-walking
  interface-properties provider.
- [x] 2.8 Own `RpcInterfaceVersionProvider` replacing `GrainVersionManifest`.

## 3. DI audit (P2)
- [x] 3.1 Apply the client disposition table (design D-8): delete statistics, options
  formatters, `ClientGrainContext`, `ClientProviderRuntime`, `MessageFactory`,
  cancellation-runtime, migration hooks, internal activator providers.
- [x] 3.2 Apply the server disposition table: delete timers, statistics, placement,
  `MessagingTrace`, `CancellationSourcesExtension`, `ClientMessagingOptions` block;
  `RpcGrainRuntime.TimerRegistry` throws `NotSupportedException`.
- [x] 3.3 Verify no remaining internal-type registration in either defaults file.

## 4. Accessor-impossible internals (P3)
- [x] 4.1 `MultiServerManifestProvider`: own updates stream (no
  `Orleans.Runtime.Utilities.AsyncEnumerable<T>`).
- [x] 4.2 `RpcConnection` + `RpcServer`: own interface→implementation method map (no
  `InterfaceToImplementationMappingCache`), behavior-identical legacy streaming dispatch.

## 5. OrleansInternals shim
- [x] 5.1 `OrleansInternals` static class (`RuntimeContext` set/reset/current via
  `[UnsafeAccessorType]`); `SimpleRpcGrainContext` uses it.
- [x] 5.2 Startup self-check wired into server startup; fails with exception naming the
  missing member.

## 6. Package flip
- [x] 6.1 Stock `Microsoft.Orleans.*` 9.1.2 selection — implemented as per-reference
  `VersionOverride="9.1.2"` plus `CentralPackageTransitivePinningEnabled=false` under
  `src/Rpc`/`test/Rpc` (the central pins keep mapping those ids to the `-granville-shim`
  builds for other repo consumers).
- [x] 6.2 Conditional `ItemGroup`s in all `src/Rpc` + `test/Rpc` csproj
  (default stock; `UseGranvilleOrleans=true` → Granville) + `GRANVILLE_ORLEANS` define.
- [x] 6.3 net10.0 TFM across `src/Rpc` + `test/Rpc`; root `global.json` → SDK 10.
- [x] 6.4 `build-granville-rpc-packages.ps1` passes `-p:UseGranvilleOrleans=true`.
- [x] 6.5 Full `test/Rpc` suite green against stock packages (default build).
- [x] 6.6 Fork pipeline still builds (`UseGranvilleOrleans=true` compile pass).

## 7. Docs / bookkeeping
- [x] 7.1 Update `FORK-EXIT-SPIKE.md` dispositions (done for probe rows) and
  `src/Rpc/docs/` where they reference deleted types.
- [x] 7.2 Mark WP-R Stage 1 done in `granville/docs/AI-PROMPTS-2026-07.md`.

## 8. Validation-1 fix pass (reviews/validation-1.md)
- [x] 8.1 F1: delete the `"Rpc"`-substring binding heuristic; keyed (`"rpc"`)
  `GrainReferenceActivator` on both hosts with the RPC provider binding every pair (D-12);
  no unkeyed RPC provider/runtime registrations (also covers F4's hijack vectors).
- [x] 8.2 F2: `GrainCancellationTokenNotSupportedCodec` registered via
  `TypeManifestOptions.FieldCodecs` on both hosts (D-13); D-8 row and proposal corrected.
- [x] 8.3 F3: stock-flavor packs carry a `-stock` prerelease suffix (D-14).
- [x] 8.4 F5: server references stamped with manifest `[Version]` + `Unordered` (server
  `RpcInterfaceVersionProvider`).
- [x] 8.5 F6: typed server reference without a proxy fails with an actionable error.
- [x] 8.6 F7: `DeleteObjectReference` throws `NotSupportedException` (both factories +
  `RpcClusterClient`).
- [x] 8.7 F8: design D-4/D-5 corrected to match the code.
- [x] 8.8 Regression tests: `ReferenceBindingTests` + plain-named test grain
  (`TestApp.Contracts.IPlainNamedGrain`); full `test/Rpc` suite green on stock packages.
