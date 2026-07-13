## ADDED Requirements

### Requirement: Stock Orleans Package Pin

Granville RPC SHALL consume stock `Microsoft.Orleans.*` NuGet packages at one explicit stable
10.2.x version and SHALL NOT require an Orleans source merge for a release-line update.

#### Scenario: Scoped dependency graph
- **WHEN** restoring projects under `src/Rpc/` and `test/Rpc/`
- **THEN** every direct `Microsoft.Orleans.*` dependency SHALL resolve to version `10.2.1`
- **AND** no scoped dependency SHALL resolve to the previous `9.1.2` pin
- **AND** no scoped project SHALL require a forked `Granville.Orleans.*` assembly

#### Scenario: Upstream source isolation
- **WHEN** applying the Orleans 10.2.1 upgrade
- **THEN** no upstream remote or source tag SHALL be required
- **AND** upstream Orleans implementation files SHALL remain unchanged

### Requirement: Granville Version Alignment

Granville package versions SHALL identify the compatible Orleans line with a separate Granville
revision component.

#### Scenario: First build on the Orleans 10.2.1 line
- **WHEN** evaluating the repository version properties after the upgrade
- **THEN** `VersionPrefix` SHALL be `10.2.1`
- **AND** `GranvilleRevision` SHALL be `1`
- **AND** the resulting Granville package version SHALL be `10.2.1.1`

### Requirement: Orleans 10 RPC Compatibility

Granville RPC SHALL adapt to Orleans 10 serialization and codec APIs without copying Orleans
internals or weakening serialization failures.

#### Scenario: RPC serialization suite
- **WHEN** the RPC test suite serializes generated invokables, responses, and stream payloads
- **THEN** all supported values SHALL round-trip using Orleans 10.2.1
- **AND** unsupported values SHALL fail with an actionable error rather than a silent fallback

#### Scenario: Keyed DI coexistence
- **WHEN** Granville RPC and Orleans services share a dependency-injection container
- **THEN** the RPC services SHALL remain available through the `"rpc"` key
- **AND** the Orleans services SHALL not be replaced by the RPC registrations

### Requirement: Runtime Internal-Surface Canary

Every release-line update SHALL runtime-test the unsafe-accessor bindings used by
`OrleansInternals` against the exact stock Orleans package pin.

#### Scenario: Matching accessor surface
- **WHEN** the fork-exit probe runs against Microsoft Orleans 10.2.1
- **THEN** every required binding SHALL be invoked successfully
- **AND** the probe SHALL exit successfully

#### Scenario: Drifted accessor surface
- **WHEN** a required internal member cannot bind or its runtime behavior is incompatible
- **THEN** the probe SHALL fail before the full RPC suite or release tag step
- **AND** the failure SHALL identify the binding which drifted

### Requirement: Per-Release Dependency Sync Routine

The repository SHALL provide a PowerShell routine and checklist for validating each stable Orleans
dependency update.

#### Scenario: Successful release-line validation
- **WHEN** a maintainer runs `granville/scripts/sync-upstream.ps1` for an explicit stable version
- **THEN** the routine SHALL verify the scoped package pin
- **AND** run the fork-exit probe canary
- **AND** run the RPC build and test suite
- **AND** stop before creating a git tag

#### Scenario: Release tagging
- **WHEN** all automated gates pass and the upgrade branch has been reviewed
- **THEN** the checklist SHALL instruct the maintainer to commit and create the Granville release tag
- **AND** tagging SHALL remain an explicit maintainer action

