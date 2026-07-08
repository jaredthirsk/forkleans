## Context

This is a major version upgrade from Orleans 9.1.2 to Orleans 10.0.0. The Granville fork must maintain compatibility with the upstream Orleans codebase while preserving all Granville-specific functionality (RPC, assembly renaming, shim packages).

Key stakeholders:
- Granville RPC consumers who depend on the forked Orleans packages
- Third-party package users (e.g., UFX.Orleans.SignalRBackplane)
- Shooter sample application demonstrating RPC capabilities

## Goals / Non-Goals

### Goals
- Upgrade to Orleans 10.0.0 as the base version
- Maintain all existing Granville RPC functionality
- Keep compatibility shims functional for third-party package support
- Update all build scripts and tooling for Orleans 10
- Document any breaking changes for downstream consumers

### Non-Goals
- Adopting new Orleans 10 features like NATS streaming or Durable Jobs (can be separate future work)
- Supporting both Orleans 9.x and 10.x simultaneously
- Changing Granville RPC's core protocol or architecture

## Decisions

### Decision 1: Target Framework Strategy
**What**: Target `net10.0` as the primary framework, dropping `net8.0` and `netstandard2.0`

**Why**: Orleans 10 targets .NET 8.0 and .NET 10.0. Since we want to simplify maintenance and the Shooter sample already uses .NET 9.0, moving to .NET 10.0 aligns with LTS strategy and future-proofs the fork.

**Alternatives considered**:
- Multi-target `net8.0;net10.0` - increases complexity and testing burden
- Stay on `net8.0` - limits access to .NET 10 features and performance improvements

### Decision 2: ADO.NET Migration Approach
**What**: Update SQL Server invariant to use `Microsoft.Data.SqlClient` instead of deprecated `System.Data.SqlClient`

**Why**: Orleans 10 made this change upstream. We must follow to maintain compatibility.

**Migration path**:
- Update `AdoNetInvariants.cs` to reference new provider
- Update `DbConnectionFactory.cs` type mappings
- Document change for ADO.NET persistence users

### Decision 3: Obsolete Attribute Handling
**What**: Keep deprecated attributes but add compiler warnings via documentation

**Why**: `OrleansConstructorAttribute` and `[Unordered]` are marked obsolete but still functional. Removing them would break existing code unnecessarily.

**Migration path**:
- Document deprecation in upgrade notes
- Consider adding Roslyn analyzer warnings in future release

### Decision 4: Version Number Reset
**What**: Reset to `10.0.0.1` (VersionPrefix=10.0.0, GranvilleRevision=1)

**Why**: Major version upgrade warrants fresh revision numbering. Maintains clear version lineage.

### Decision 5: Aspire Upgrade to 13.x
**What**: Upgrade Aspire SDK from 9.3.1 to 13.1.0

**Why**: Aspire 13 is the current supported version. Staying on 9.x means missing security updates and improvements. Aspire only supports the latest major release.

**Notes**: Aspire 13 rebranded from ".NET Aspire" to just "Aspire" and added polyglot support (Python, JavaScript). We only use .NET features so this should be straightforward.

## Risks / Trade-offs

### Risk: Third-Party Package Compatibility
**Risk**: Third-party Orleans packages may not yet support Orleans 10

**Mitigation**:
- Test UFX.Orleans.SignalRBackplane compatibility
- Shim packages provide type forwarding which should handle most cases
- Document known incompatibilities

### Risk: Merge Conflicts with Upstream
**Risk**: Major version may have structural changes causing merge conflicts

**Mitigation**:
- Use existing `Update-Fork.ps1` and `Fix-Fork.ps1` scripts
- Follow minimal modification strategy documented in `MODIFICATIONS-TO-UPSTREAM.md`
- Create backup branch before upgrade

### Risk: Breaking Changes for Downstream Consumers
**Risk**: API changes may break existing Granville RPC consumers

**Mitigation**:
- Document all breaking changes in release notes
- Version bump to 10.x clearly signals major changes
- Shooter sample serves as integration test

## Migration Plan

### Phase 1: Preparation
1. Create backup branch from current main
2. Document current state with `Assess-UpstreamChanges.ps1`
3. Review Orleans 10 release notes in detail

### Phase 2: Core Upgrade
1. Fetch upstream Orleans 10 tags
2. Merge upstream changes into fork
3. Run `Fix-Fork.ps1` to apply namespace conversions
4. Resolve any merge conflicts

### Phase 3: Framework Updates
1. Update target frameworks in all csproj files
2. Update `Directory.Build.props` version numbers
3. Rebuild and fix any compilation errors

### Phase 4: ADO.NET Migration
1. Update SQL Server invariant references
2. Test ADO.NET persistence (if applicable)

### Phase 5: Validation
1. Build all Granville components: `build-all-granville.ps1`
2. Build and run Shooter sample
3. Test type-forwarding shims
4. Run Orleans test suite

### Phase 6: Documentation
1. Update `MODIFICATIONS-TO-UPSTREAM.md`
2. Update `SYNC-FROM-UPSTREAM.md` references
3. Create upgrade guide for consumers
4. Update version references throughout documentation

### Rollback
If critical issues found:
```bash
git checkout backup-pre-upgrade-orleans10
git reset --hard backup-pre-upgrade-orleans10
```

## Open Questions

1. **UFX.Orleans.SignalRBackplane**: Has it been updated for Orleans 10? Need to verify or plan workaround during implementation.

2. **CancelRequestOnTimeout Default**: The default changed to `false`. Need to verify if Granville RPC relies on the previous behavior during testing.

3. **net8.0 Multi-targeting**: Deferred for now. If there's demand from consumers, we can add `net8.0` target in a future release.
