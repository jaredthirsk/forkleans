## 1. Preparation

- [ ] 1.1 Create backup branch: `git checkout -b backup-pre-upgrade-orleans10`
- [ ] 1.2 Run `Assess-UpstreamChanges.ps1` to document current fork state
- [ ] 1.3 Verify .NET 10 SDK is installed (`dotnet --list-sdks`)
- [ ] 1.4 Review Orleans 10 release notes for any additional breaking changes

## 2. Upstream Merge

- [ ] 2.1 Add/verify upstream remote: `git remote add upstream https://github.com/dotnet/orleans.git`
- [ ] 2.2 Fetch upstream tags: `git fetch upstream --tags`
- [ ] 2.3 Create upgrade branch: `git checkout -b upgrade-orleans-10`
- [ ] 2.4 Merge Orleans 10: `git merge v10.0.0` (resolve conflicts)
- [ ] 2.5 Run `Fix-Fork.ps1` to re-apply Granville namespace conversions

## 3. Version Number Updates

- [ ] 3.1 Update `/Directory.Build.props`:
  - `VersionPrefix` → `10.0.0`
  - `GranvilleRevision` → `1`
  - `AssemblyVersion` → `10.0.0.0`
- [ ] 3.2 Update `/granville/current-revision.txt` to `1`
- [ ] 3.3 Verify version appears correctly in build output

## 4. Target Framework Updates

- [ ] 4.1 Update `/src/Directory.Build.props`:
  - `DefaultTargetFrameworks` → `net10.0`
  - Remove/update `CompatibilityTargetFrameworks` if needed
- [ ] 4.2 Update `/test/Directory.Build.props`:
  - `TestTargetFrameworks` → `net10.0`
  - `MinTestTargetFramework` → `net10.0`
- [ ] 4.3 Update all `/src/Rpc/**/*.csproj` to `net10.0`
- [ ] 4.4 Update all `/granville/samples/Rpc/**/*.csproj` to `net10.0`

## 5. ADO.NET Provider Migration

- [ ] 5.1 Update `/src/AdoNet/Shared/Storage/AdoNetInvariants.cs`:
  - Change `InvariantNameSqlServer` value if needed
- [ ] 5.2 Update `/src/AdoNet/Shared/Storage/DbConnectionFactory.cs`:
  - Update `System.Data.SqlClient` → `Microsoft.Data.SqlClient` references
- [ ] 5.3 Add `Microsoft.Data.SqlClient` package reference if needed

## 6. Build Granville Components

- [ ] 6.1 Run `./granville/scripts/build-granville-full.ps1` (fix any errors)
- [ ] 6.2 Run `./granville/scripts/build-granville-orleans-packages.ps1`
- [ ] 6.3 Run `./granville/scripts/build-shims.ps1`
- [ ] 6.4 Run `./granville/scripts/build-granville-rpc-packages.ps1`

## 7. Aspire Upgrade

- [ ] 7.1 Update `Shooter.AppHost.csproj` Aspire SDK from `9.3.1` to `13.1.0`
- [ ] 7.2 Update `Aspire.Hosting.AppHost` package reference to 13.x
- [ ] 7.3 Update `Microsoft.Extensions.ServiceDiscovery` in ServiceDefaults to 13.x
- [ ] 7.4 Review Aspire 13 breaking changes and update AppHost code if needed
- [ ] 7.5 Verify AppHost builds and runs successfully

## 8. Build Shooter Sample

- [ ] 8.1 Update Shooter project package references if needed
- [ ] 8.2 Run `./granville/scripts/build-shooter-sample.ps1`
- [ ] 8.3 Start AppHost and verify basic functionality
- [ ] 8.4 Run Shooter tests: `cd granville/samples/Rpc/test && ./run-tests.sh --simple`

## 9. Validation

- [ ] 9.1 Verify Orleans.sln still builds: `dotnet build Orleans.sln`
- [ ] 9.2 Run Orleans test subset: `dotnet test Orleans.sln --filter "Category!=BVT"` (smoke test)
- [ ] 9.3 Test type-forwarding shims work correctly
- [ ] 9.4 Verify Granville RPC codegen works properly

## 10. Documentation Updates

- [ ] 10.1 Update `/granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`:
  - Update "Current Orleans Base Version" to 10.0.0
  - Document any new modifications required
- [ ] 10.2 Update `/granville/fork-maintenance/procedures/SYNC-FROM-UPSTREAM.md`:
  - Update version references
  - Document Orleans 10-specific considerations
- [ ] 10.3 Update `/openspec/project.md` (tech stack: .NET 10, Aspire 13)

## 11. Finalization

- [ ] 11.1 Run `Assess-UpstreamChanges.ps1` to document final state
- [ ] 11.2 Commit changes with descriptive message
- [ ] 11.3 Merge upgrade branch to main
- [ ] 11.4 Tag release: `git tag v10.0.0.1`
