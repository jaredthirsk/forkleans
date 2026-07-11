# orleans-integration — deltas for exit-orleans-fork

## ADDED Requirements

### Requirement: Build against stock Microsoft.Orleans packages

Granville RPC (`src/Rpc`) and its test suite (`test/Rpc`) SHALL build and pass against the
official `Microsoft.Orleans.*` NuGet packages (version 9.1.2) from nuget.org, without
`InternalsVisibleTo` grants and without referencing forked Orleans assemblies, as the default
build configuration.

#### Scenario: Default build uses stock packages

- **WHEN** `src/Rpc` or `test/Rpc` is built with no extra MSBuild properties
- **THEN** all Orleans dependencies resolve to `Microsoft.Orleans.*` 9.1.2 packages and the
  build succeeds

#### Scenario: Test suite green on stock packages

- **WHEN** the `test/Rpc` suite runs against the default (stock-package) build
- **THEN** all tests pass

#### Scenario: Fork pipeline still supported until retirement

- **WHEN** the build is invoked with `UseGranvilleOrleans=true` (as the fork packaging scripts
  do)
- **THEN** the same sources compile against `Granville.Orleans.*` packages, preserving the
  forked distribution channel until it is retired

#### Scenario: The two build flavors never share a package identity

- **WHEN** a `src/Rpc` project is packed in the default (stock) flavor
- **THEN** the produced package version carries a `-stock` prerelease suffix, distinct from the
  plain `x.y.z.N` version the fork flavor produces, so neither flavor can overwrite the other
  in a feed or in the NuGet global cache

### Requirement: Grain-reference binding is explicit and name-agnostic

RPC grain-reference binding SHALL NOT depend on type-name conventions. Each RPC host SHALL own
a keyed (`"rpc"`) `GrainReferenceActivator` containing exactly the RPC activator provider,
which binds every grain/interface pair; in Orleans-coexistence hosts the keyed-DI boundary
decides which system binds a reference, and no RPC reference-activation provider or reference
runtime SHALL be registered as an unkeyed service.

#### Scenario: Conventionally-named interfaces bind and dispatch

- **WHEN** a standalone RPC client calls `GetGrain<T>` for a grain interface with no `"Rpc"`
  substring anywhere in its fully-qualified name (e.g. `MyApp.Grains.IOrderGrain`)
- **THEN** a proxy-backed RPC reference is created and its calls dispatch over the RPC
  transport

#### Scenario: Typed server-side reference without a generated proxy fails actionably

- **WHEN** server-side code requests a typed grain reference for an interface that has no
  code-generated proxy in `TypeManifestOptions.InterfaceProxies`
- **THEN** reference creation fails with an error that names the interface and points at
  Orleans code generation, rather than returning a reference that does not implement the
  requested interface

#### Scenario: Server-side references carry manifest metadata

- **WHEN** server-side code creates a typed grain reference
- **THEN** the reference carries the interface's `[Version]` from the RPC manifest and the
  grain's `Unordered` property, matching Orleans' reference-activation semantics

### Requirement: GrainCancellationToken is explicitly unsupported

Serializing or deserializing a `GrainCancellationToken` over Granville RPC SHALL fail with a
`NotSupportedException` that names the type and directs the consumer to plain
`System.Threading.CancellationToken`, rather than failing with a dependency-injection error.
(Orleans' own codec requires the internal `IGrainCancellationTokenRuntime`; RPC cancellation
is `CancellationToken`-based.)

#### Scenario: Clear error instead of a DI failure

- **WHEN** an RPC client or server serializes a grain call argument of type
  `GrainCancellationToken`
- **THEN** the call fails with a `NotSupportedException` recommending `CancellationToken`, not
  an `InvalidOperationException` about resolving `IGrainCancellationTokenRuntime`

### Requirement: Orleans internal access confined to an audited accessor shim

All access to Orleans-internal APIs SHALL be confined to a single `OrleansInternals` static
class using `[UnsafeAccessor]`/`[UnsafeAccessorType]`; no Orleans-internal type SHALL be
implemented, subclassed, or registered in dependency injection, and no reflection SHALL be used
to reach Orleans internals outside that class.

#### Scenario: RuntimeContext is the only internal dependency

- **WHEN** the RPC server activates a grain
- **THEN** the ambient `RuntimeContext` is set and reset through `OrleansInternals` accessors,
  and no other Orleans-internal API is invoked anywhere in `src/Rpc`

#### Scenario: Accessor bindings verified at startup

- **WHEN** the RPC server starts against an Orleans release where an accessor target is
  missing or has changed shape
- **THEN** startup fails with an exception that names the missing Orleans member, rather than
  failing later at first grain activation

### Requirement: Grain factory and manifest built on public Orleans APIs

The RPC grain factory SHALL implement the public `IGrainFactory` contract over public Orleans
primitives (`GrainReferenceActivator`, `GrainInterfaceTypeResolver`,
`GrainInterfaceTypeToGrainTypeResolver`), and the RPC server manifest SHALL be constructed from
the public `IGrainPropertiesProvider`/`IGrainInterfacePropertiesProvider` provider sets and
`GrainTypeOptions`. The internal contracts `IRuntimeClient`, `IInternalGrainFactory`, and
`IInternalClusterClient` SHALL NOT be implemented or exposed; `IClusterClient` is the public
client contract.

#### Scenario: Grain reference creation without internal factories

- **WHEN** a client resolves `IRpcClient`/`IClusterClient` and calls `GetGrain<T>(key)`
- **THEN** a proxy-backed RPC grain reference is returned, created through the public
  `GrainReferenceActivator`, with the interface version taken from the RPC manifest

#### Scenario: Manifest carries interface versions and implemented-interface mappings

- **WHEN** the RPC server builds its grain manifest
- **THEN** grain entries carry type-name and implemented-interface properties and interface
  entries carry `[Version]` metadata, produced by RPC-owned providers on public interfaces

### Requirement: net10.0 target framework

`src/Rpc` and `test/Rpc` SHALL target `net10.0` exclusively; `[UnsafeAccessorType]` is the only
internal-access mechanism and requires the .NET 10 runtime (no net8.0 asset, no reflection
fallback).

#### Scenario: Single target framework

- **WHEN** any `src/Rpc` or `test/Rpc` project is built
- **THEN** it targets `net10.0` only
