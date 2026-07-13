Fix commits: 61ab98391..3541451d1

# WP3.1-3.2 validation — newcomer bootstrap and HelloRpc review

Date: 2026-07-13

## Result

HelloRpc ran successfully. A full `pwsh granville/scripts/bootstrap.ps1` run completed with exit status 0 and printed:

```text
[4/4] HelloRpc completed successfully.
Hello, developer! (reliable)
Observer callback: pulse 1 (unreliable method)
```

The sample also ran successfully using its manual server/client commands once the NuGet package, HTTP-cache, and plugin-cache paths were made writable.

This validation did not start from a pristine worktree because the repository already had tracked edits/deletions and untracked files. I did not discard those changes. That means the exact pristine-worktree acceptance condition could not be reproduced here; the bootstrap itself did not depend on those changes failing.

No source or script fixes were made.

## Friction encountered, in order

1. The worktree was not clean at the start. `git status --short --branch` showed many pre-existing tracked modifications and deletions plus untracked files. A newcomer following the request literally cannot tell which changes belong to the checkout without first cleaning or stashing them, and destructive cleanup would risk deleting someone else's work.

2. The root `granville/README.md` quick start does not state the prerequisites before the first command. It says to run `pwsh granville/scripts/bootstrap.ps1`, but the bootstrap requires PowerShell 7 and the .NET 10 SDK. The bootstrap does check for .NET 10 and gives a useful error if it is absent, but PowerShell itself must already be installed to reach that check. The environment used for this validation already had `pwsh` and .NET SDK 10.0.301, so no missing-prerequisite failure occurred.

3. The root quick start describes the bootstrap as running the “front-door sample”, then immediately sends the newcomer to the Shooter sample. It does not mention `HelloRpc` by name. The HelloRpc README, including its prerequisite statement, is only printed after the bootstrap has already built and run successfully. A first-time user who wants to understand or run the small sample has to discover it rather than being led to it.

4. The bootstrap performs a substantial first-run build and emits a very large warning wall even though every build succeeds. The captured run contained 366 `warning CS` lines, including repeated summaries; the warnings were primarily nullable-reference diagnostics in the RPC client, server, LiteNetLib, and Ruffles projects. Package packing also repeatedly reported that generated Granville packages were missing readmes. None of these warnings blocked the sample, but they make it difficult for a newcomer to distinguish expected setup noise from a real problem.

5. The package build and HelloRpc build completed successfully. HelloRpc built with 0 warnings and 0 errors, so there was no build failure to recover from.

6. During the first run, the client printed the successful greeting and callback, but the bootstrap did not return immediately. The server intentionally has `--exit-after-ms 15000`, and the script waits for that timed shutdown; I interrupted the first attempt before the window elapsed. A full rerun with a sufficiently long timeout returned status 0 and printed the final success marker. The behavior is correct but the delay after the visible success output is not explained by the root quick start.

7. The successful client run emitted this warning:

   ```text
   No Granville-generated proxy types found. Make sure Granville code generation is enabled and assemblies are loaded.
   ```

   The RPC call and observer callback still worked. However, this is confusing in a front-door sample whose README says the contracts are generated and whose purpose is to demonstrate the generated RPC path. It reads like a diagnostic failure even though the run succeeds, and it is not explained in the sample README.

8. The sample README's manual commands are relative to the sample directory, but the README does not explicitly say to `cd granville/samples/HelloRpc` first. Running `dotnet run --project HelloRpc.Server ...` from the repository root fails immediately with `The provided file path does not exist: HelloRpc.Server.` Running from `granville/samples/HelloRpc` works when the package/cache locations are writable.

9. In this execution environment, the manual commands initially failed before building because NuGet tried to write `/home/jared/.nuget/packages` and then `/home/jared/.local/share/NuGet/http-cache`, both of which are read-only here. Setting `NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH`, and `NUGET_PLUGINS_CACHE_PATH` to writable temporary directories made the exact manual server/client flow pass. This is environment-specific rather than an inherent failure on an ordinary writable developer machine, but the README does not explain that bootstrap uses temporary cache/feed locations or how to override them.

## Ranked findings

### Medium — root onboarding does not identify the actual front-door sample or prerequisites

The only root quick-start path is `pwsh granville/scripts/bootstrap.ps1`, followed by Shooter instructions. HelloRpc is the sample that the bootstrap actually builds and runs, but its name and its .NET 10 / PowerShell 7 prerequisites are not visible until after a successful run. A newcomer on a machine without those tools has to discover the requirements through failure, and a newcomer following the root README is directed toward a larger, unrelated sample immediately afterward.

### Medium — successful HelloRpc execution reports a contradictory proxy-generation warning

The client completes both demonstrated operations, but the runtime says it found zero Granville-generated proxy types. This undermines the sample's central teaching point and makes a successful run look unhealthy. At minimum, the warning needs an explanation in the sample or the sample's generation/runtime setup needs to make the warning disappear.

### Low — build output is noisy on a first run

The build succeeds, but hundreds of nullable warnings and repeated missing-package-readme warnings obscure the meaningful acceptance signal. This is primarily broader repository/package-build noise rather than HelloRpc source noise, but it is encountered directly by every newcomer using the one-command path.

### Low — manual README commands omit their required working directory

The commands are valid from `granville/samples/HelloRpc`, not from the repository root where the root quick start starts the user. The required `cd` should be explicit if these commands are intended as a newcomer fallback.

### Low — visible success precedes the bootstrap's final completion by the server timer

The timed shutdown is deterministic and eventually succeeds, so this is not a functional failure. Still, a newcomer sees the greeting and callback and then waits without an immediate explanation for why the command has not finished.

### Informational — sample size and code quality meet the requested shape

Counting all non-generated files under `granville/samples/HelloRpc/` gives 244 lines total, including the solution, README, project files, package props, and NuGet config. The three C# files total 127 lines. It is genuinely under 300 LOC.

The sample is genuinely instructive: the contracts show a reliable method and an explicitly unreliable method, the server shows registration and a grain implementation, and the client shows keyed RPC DI, an object-reference observer, callback synchronization, and deterministic cleanup. Comments explain the non-obvious choices without overwhelming the code.

The checked-in sample contains no obvious debugging cruft: no TODO/FIXME markers, commented-out experiments, debug-only logging, or temporary dumps. The console greeting, callback output, and `--exit-after-ms` switch are part of the demonstration/acceptance flow. The runtime proxy warning is the only debugging-like artifact visible during normal execution.

## Stage 3 dispositions

The findings were independently checked from a detached clean worktree at the validator's
implementation commit (`f760171ea`). The clean-worktree bootstrap completed successfully with
PowerShell 7.6.3 and .NET SDK 10.0.301. Findings which depended on the validator's already-dirty
checkout are marked disputed; the remaining confirmed findings were fixed or explicitly deferred
below.

1. **Dirty worktree — disputed.** A clean detached worktree was clean before running bootstrap, so
   this is not a newcomer product friction point. The validator correctly avoided destructive cleanup
   of its own pre-existing changes, but the acceptance procedure asks for a pristine worktree and does
   not require a user to clean an arbitrary checkout. No repository change is warranted.

2. **Root prerequisites — fixed.** The root quick start now states the PowerShell 7 and .NET 10
   prerequisites before the first command and explains that HelloRpc does not require Aspire.

3. **Root sample identification — fixed.** The root quick start now names HelloRpc, links to its
   README, and labels Shooter as the advanced sample.

4. **First-run warning wall — deferred to WP3.3.** The clean bootstrap reproduced the report:
   package packing emitted missing-readme warnings and the existing RPC package builds emitted a
   large nullable-warning wall, while HelloRpc itself built with zero warnings. This is broader
   package/build-machinery hygiene rather than a HelloRpc defect; it is tracked under WP3.3's build
   machinery consolidation scope and remains intentionally untouched in this fix pass.

5. **HelloRpc build failure recovery — rejected / not reproduced.** The clean bootstrap built
   Contracts, Server, and Client successfully with 0 warnings and 0 errors. There was no failure to
   recover from.

6. **Post-success shutdown delay — fixed.** The clean bootstrap reproduced the deterministic wait
   caused by `--exit-after-ms 15000`. Bootstrap now uses a 5-second self-shutdown window and waits
   at most 10 seconds for the clean exit, with an explanatory comment in the script. This preserves
   deterministic cleanup while returning promptly after the client result.

7. **Contradictory proxy-generation warning — fixed.** The clean bootstrap reproduced the warning:
   stock Orleans code generation populated the public `TypeManifestOptions.InterfaceProxies` path,
   while the legacy Granville-specific scan found zero types and logged a warning. The scan's empty
   result is normal in the stock package flavor, so it is now debug-level and explains the manifest
   fallback. The successful call and observer callback remain the regression gate.

8. **Manual command working directory — fixed.** Running the documented project name from the
   repository root reproduced `The provided file path does not exist: HelloRpc.Server.` The sample
   README now uses two explicit terminals, `cd granville/samples/HelloRpc`, and project-file paths.

9. **Read-only NuGet caches — fixed as documentation guidance.** From the sample directory, the
   exact manual command reproduced a restore failure when `/home/jared/.nuget/packages` was read-only.
   Bootstrap already isolates all three NuGet cache locations in temporary directories; the sample
   README now explains that behavior and provides PowerShell overrides for manual runs in similarly
   restricted environments. This is environment-specific and is not treated as a package/runtime
   defect.

10. **Sample size and code quality — confirmed, no change needed.** The validator's 244-line total
    (127 C# lines) and its no-debugging-cruft assessment remain consistent with inspection.

## Additional pristine-clone checks

The first truly empty detached worktree exposed two bootstrap defects which were not present in the
validator's environment because its ignored build/feed state was already populated:

- **Missing local feed directory — fixed.** With no `Artifacts/Release` directory, restore failed
  before the first package build because the repository NuGet configuration references that source.
  Bootstrap now creates the directory before invoking the package build (`5aa6b57e5`).
- **PID-only temporary cache names — fixed.** A repeated run reused a prior `$PID` directory and
  restored an old RPC package, making the fixed proxy log message appear to regress. Bootstrap now
  uses a GUID in both temporary cache and log paths (`3541451d1`).

After both fixes, a fresh detached worktree with fresh per-run caches completed bootstrap with exit
status 0, printed the reliable greeting and observer callback, and emitted no proxy-generation
warning. The expected broader nullable/readme build warnings remain the deferred WP3.3 item above.
