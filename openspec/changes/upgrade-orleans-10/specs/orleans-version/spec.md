## ADDED Requirements

### Requirement: Orleans 10 Base Version

The Granville Orleans fork SHALL be based on Microsoft Orleans version 10.0.0.

#### Scenario: Version identification
- **WHEN** checking the Orleans base version
- **THEN** the `VersionPrefix` in `Directory.Build.props` SHALL be `10.0.0`
- **AND** the `AssemblyVersion` SHALL be `10.0.0.0`

#### Scenario: Granville versioning
- **WHEN** building Granville packages
- **THEN** the package version SHALL follow the format `10.0.0.{revision}`
- **AND** the initial revision SHALL be `1` (producing `10.0.0.1`)

### Requirement: .NET 10 Target Framework

All Granville Orleans and Granville RPC assemblies SHALL target .NET 10.0 as the primary framework.

#### Scenario: Core Orleans assemblies
- **WHEN** building Granville Orleans assemblies (e.g., `Granville.Orleans.Core`)
- **THEN** the target framework SHALL be `net10.0`

#### Scenario: Granville RPC assemblies
- **WHEN** building Granville RPC assemblies (e.g., `Granville.Rpc.Client`)
- **THEN** the target framework SHALL be `net10.0`

#### Scenario: Shooter sample application
- **WHEN** building the Shooter sample projects
- **THEN** all projects SHALL target `net10.0`

### Requirement: ADO.NET Provider Compatibility

The Granville Orleans fork SHALL use `Microsoft.Data.SqlClient` as the SQL Server ADO.NET provider, consistent with Orleans 10 upstream.

#### Scenario: SQL Server invariant
- **WHEN** configuring SQL Server persistence or clustering
- **THEN** the ADO.NET invariant configuration SHALL support `Microsoft.Data.SqlClient`

### Requirement: Aspire 13 SDK

The Shooter sample application SHALL use Aspire 13.x for orchestration.

#### Scenario: AppHost SDK version
- **WHEN** building Shooter.AppHost
- **THEN** the Aspire.AppHost.Sdk version SHALL be `13.1.0` or later

#### Scenario: Aspire packages
- **WHEN** referencing Aspire hosting packages
- **THEN** the package versions SHALL be from the 13.x release line

## MODIFIED Requirements

### Requirement: Shim Package Compatibility

The Granville shim packages SHALL provide type forwarding for Orleans 10.0.0 assemblies.

#### Scenario: Third-party package compatibility
- **WHEN** a third-party package references `Microsoft.Orleans.Core` version 10.x
- **THEN** the `Microsoft.Orleans.Core` shim package (version `10.0.0.x-granville-shim`) SHALL forward types to `Granville.Orleans.Core`
- **AND** runtime assembly resolution SHALL succeed

#### Scenario: Type forwarding for Orleans 10 types
- **WHEN** code compiled against official Orleans 10 assemblies runs with Granville shims
- **THEN** all public types SHALL be successfully resolved via type forwarding

## REMOVED Requirements

### Requirement: Orleans 9.x Support

Support for Orleans 9.x base versions is removed.

**Reason**: Major version upgrade to Orleans 10 requires clean break from 9.x to reduce maintenance complexity.

**Migration**: Consumers must upgrade to Granville Orleans 10.0.0.x packages. No side-by-side support with 9.x.

### Requirement: netstandard2.0 Compatibility

Support for `netstandard2.0` target framework is removed.

**Reason**: Orleans 10 dropped netstandard2.0 support upstream. .NET 10.0 is the minimum supported framework.

**Migration**: Consumers must target .NET 8.0 or later (.NET 10.0 recommended for full compatibility).

### Requirement: System.Data.SqlClient Support

Direct support for `System.Data.SqlClient` ADO.NET provider is removed.

**Reason**: Orleans 10 replaced the obsolete `System.Data.SqlClient` with `Microsoft.Data.SqlClient`.

**Migration**: Update connection strings and provider configuration to use `Microsoft.Data.SqlClient`. The package must be explicitly referenced in consuming projects.
