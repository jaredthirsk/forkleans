# Change: Upgrade to Orleans 10 (Drop Orleans 9.x Support)

## Why

Orleans 10.0.0 has been released with improved performance, new features (NATS streaming, BigInteger codec, Durable Jobs), and API modernization. Upgrading ensures this fork stays current with the Orleans ecosystem and benefits from upstream improvements. This is a major version upgrade that will drop support for Orleans 9.x to simplify maintenance.

## What Changes

### Framework Target Changes
- **BREAKING**: Upgrade from `net8.0` to `net10.0` as the primary target framework
- **BREAKING**: Drop `netstandard2.0` compatibility target (Orleans 10 dropped it)
- Update all Granville RPC projects to target `net10.0`
- Update Shooter sample projects (already on `net9.0`) to `net10.0`

### Version Number Changes
- Update `VersionPrefix` from `9.1.2` to `10.0.0`
- Reset `GranvilleRevision` to `1` for fresh 10.0.0 versioning (becomes `10.0.0.1`)
- Update `AssemblyVersion` from `9.0.0.0` to `10.0.0.0`
- Update upstream sync documentation to reference Orleans 10

### Breaking Changes from Orleans 10 to Address
1. **ADO.NET Provider**: Replace `System.Data.SqlClient` references with `Microsoft.Data.SqlClient` in ADO invariants
2. **OrleansConstructorAttribute**: Now marked obsolete - document migration path
3. **[Unordered] Attribute**: Now marked obsolete - update documentation
4. **CancelRequestOnTimeout**: Default changed to `false` - review impact on Granville RPC

### Package Reference Updates
- Update all `Granville.Orleans.*` package references to `10.0.0.x`
- Update `Microsoft.Orleans.*` shim package versions to `10.0.0.x-granville-shim`
- Review and update third-party package compatibility (e.g., UFX.Orleans.SignalRBackplane)

### Aspire Upgrade
- Upgrade Aspire SDK from `9.3.1` to `13.1.0` in Shooter.AppHost
- Update `Aspire.Hosting.AppHost` and related packages to 13.x
- Note: Aspire 13 is now polyglot (supports Python/JS) but we only use .NET features

### New Orleans 10 Features Available
- NATS Stream Provider (optional adoption)
- BigInteger codec support
- Durable Jobs (Reminders v2) - enhanced scheduling
- CancellationToken support for grain observers
- IdSpan grain identity overloads

## Impact

- Affected specs: `orleans-version` (new capability spec)
- Affected code:
  - `/Directory.Build.props` - version numbers
  - `/src/Directory.Build.props` - target frameworks
  - `/test/Directory.Build.props` - test frameworks
  - `/src/AdoNet/` - SQL client migration
  - `/src/Rpc/**/*.csproj` - framework targets
  - `/granville/samples/Rpc/**/*.csproj` - framework targets
  - `/granville/fork-maintenance/` - documentation updates
  - All shim generation scripts
