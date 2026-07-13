# Granville Orleans Fork Repository Organization

This document describes the organization structure and guidelines for the Granville Orleans fork.

## Core Principle: Minimal Upstream Modifications

We strive to keep Orleans upstream C# and other source files as untouched as possible to facilitate easier merging from upstream. All modifications to upstream files are documented in `/granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`.

## Directory Structure

### `/granville/` - All Granville-Specific Content
All Granville-specific additions that are not part of upstream Orleans are organized under the `/granville/` directory:

- **`/granville/scripts/`** - Build and maintenance scripts
  - Six canonical entry points: build, pack, bootstrap, clean, bump-version, sync-upstream
  - `/historical/` - Archived/obsolete scripts kept for reference

- **`/granville/docs/`** - Granville-specific documentation
  - `MIGRATION-TO-9.1.2-SUMMARY.md` - Migration documentation
  - `build-scripts-migration-summary.md` - Build system documentation
  - `/historical/` - Outdated documentation kept for reference

- **`/granville/test/`** - Test projects for supported Granville features
  - `fork-exit-spike/` - Stock-Orleans API canary used by dependency-sync validation

- **`/granville/samples/`** - Sample applications
  - `/Rpc/` - RPC samples including the Shooter game
  - `/Streaming/` - Streaming samples (if any)
  - `/etc/` - Other sample categories

- **`/granville/historical/compatibility-tools/`** - Retired pre-fork-exit compatibility tools
- **`/granville/historical/fork-compatibility/`** - Retired shim, redirect, codegen, and UFX experiments

- **`/granville/fork-maintenance/`** - Fork Maintenance Documentation
  - `MODIFICATIONS-TO-UPSTREAM.md` - Comprehensive list of all modifications to upstream files

- **`/granville/NuGet.config.local`** - Local NuGet configuration for testing

### `/src/Rpc/` - Granville RPC Implementation
The complete Granville RPC implementation. This remains in `/src/` (not under `/granville/`) because we hope it will be adopted into upstream Orleans.

## File Organization Guidelines

### When Adding New Files
1. **Scripts**: Place in `/granville/scripts/`
2. **Documentation**: Place in `/granville/docs/`
3. **Test Projects**: Place in `/granville/test/`
4. **Obsolete Content**: Move to appropriate `/historical/` subdirectory

### When Modifying Upstream Files
1. Minimize changes as much as possible
2. Use separate `AssemblyInfo.Granville.cs` files for Granville-specific attributes
3. Document all changes in `/granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`
4. Consider using MSBuild targets/props for build-time modifications instead of source changes

### Build Customizations
- Root `Directory.Build.targets` retains upstream Orleans behavior.
- Granville RPC package metadata lives under `src/Rpc/`; no target-file swapping is supported.

### Build Output
- **NuGet Packages**: All built NuGet packages (.nupkg files) are output to `/Artifacts/Release/`
  - This includes Granville.Rpc.* packages
  - The `/Artifacts/Release/` directory serves as a local NuGet feed for testing
  - Configure NuGet.config to include this as a package source

## Key Files for Understanding the Fork

1. **`/granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`** - Lists all upstream modifications
2. **`/granville/docs/BUILDING.md`** - Comprehensive build instructions
3. **`/granville/scripts/`** - Six canonical PowerShell entry points
4. **`/CLAUDE.md`** - Instructions for AI assistance with this codebase
5. **`/src/Rpc/docs/`** - RPC-specific documentation
6. **`/granville/docs/FORK-EXIT-SPIKE.md`** - Fork-exit decision and constraints

## Syncing with Upstream

When syncing with upstream Orleans:
1. Review `/granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`
2. Run `granville/scripts/sync-upstream.ps1` to update and validate the stock dependency pin
3. Run the fork-exit canary and RPC tests
4. Update documentation as needed

## Versioning

Granville RPC follows Orleans' three-part version and adds a fourth revision:
- Orleans: `10.2.1`
- Granville RPC: `10.2.1.2`

Use `/granville/scripts/bump-version.ps1` to manage versions.
