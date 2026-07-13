Fix commits: 62fbe1a21..6c5114080

# WP3.1-3.2 validation — newcomer bootstrap and HelloRpc review, round 2

Date: 2026-07-13

## Result

The clean-worktree bootstrap completed end-to-end. I created a detached worktree at the
current implementation commit (`fe29a8fcc`) so the shared checkout's unrelated edits and
deletions were not touched, then ran only:

```text
pwsh granville/scripts/bootstrap.ps1
```

The environment had PowerShell 7.6.3 and .NET SDK 10.0.301. Bootstrap built the Granville
packages, built the three HelloRpc projects, started the server, ran the client, and returned
status 0. The acceptance output included:

```text
[4/4] HelloRpc completed successfully.
Hello, developer! (reliable)
Observer callback: pulse 1 (unreliable method)
```

The server and client shut down cleanly. The visible end-to-end experience for the one-command
path was successful, and the round-1 bootstrap blockers did not recur.

## Round-1 findings rechecked, in order

1. **Dirty worktree — disputed / not a product friction point.** The shared checkout was still
   dirty from pre-existing work, so I preserved it and used a detached clean worktree for the
   newcomer simulation. That worktree was clean before bootstrap. A newcomer cloning the repo
   does not encounter this condition, and no destructive cleanup is warranted.

2. **Root prerequisites — fixed.** `granville/README.md` now states PowerShell 7 and the .NET
   10 SDK before the first command, and explicitly says that HelloRpc does not require Aspire.
   The installed versions satisfied those requirements.

3. **Root sample identification — fixed.** The root quick start now names HelloRpc, links to its
   README, and labels Shooter as the advanced sample. The first-contact command therefore leads
   to the same sample that bootstrap actually runs.

4. **First-run warning wall — still present, intentionally deferred to WP3.3.** The clean
   bootstrap again emitted substantial existing nullable-reference warnings from the RPC client,
   server, LiteNetLib, and Ruffles projects, plus package readme warnings while packing. These did
   not block the build or sample. HelloRpc itself built cleanly. This remains broader package/build
   machinery hygiene, as documented in the round-1 disposition, rather than a HelloRpc source
   failure.

5. **HelloRpc build failure recovery — no issue reproduced.** Contracts, Server, and Client all
   built successfully with 0 errors and no HelloRpc warnings. There was no failure to recover from.

6. **Post-success shutdown delay — fixed.** Bootstrap now starts the server with a 5-second
   shutdown window and waits up to 10 seconds for clean completion. The client result was followed
   promptly by the final completion marker; the old 15-second wait did not recur.

7. **Contradictory proxy-generation warning — fixed.** The run did not emit the earlier warning
   claiming that no generated proxy types were found. It did emit informational diagnostics that
   the legacy Granville scan found zero proxy mappings, but this is no longer presented as a
   warning and the stock Orleans manifest path successfully handled the sample call. The greeting
   and observer callback both prove the working path.

8. **Manual README working directory — fixed in the documentation.** The README now explicitly
   uses two terminals and begins each command block with `cd granville/samples/HelloRpc`.
   Relative project paths are therefore understandable and correct from the documented location.

9. **Read-only NuGet caches — partially fixed, with the cache-specific issue resolved.** The
   README now explains bootstrap's temporary package, HTTP-cache, and plugin-cache directories and
   documents PowerShell overrides for manual runs. The bootstrap itself succeeded with isolated
   writable caches. However, the manual fallback exposed the new feed issue described below before
   cache writability could become the limiting factor.

10. **Sample size and code quality — confirmed.** The checked-in HelloRpc sample remains small and
    instructive: 262 lines across its source, project, solution, package, config, and README files;
    the three C# files total 127 lines. It demonstrates reliable and unreliable calls, an observer,
    keyed RPC DI, generated contracts, and deterministic cleanup. I found no TODO/FIXME markers,
    commented-out experiments, debug dumps, or other obvious debugging cruft.

## New friction found

### Medium — README manual commands do not work after a clean bootstrap

After the successful bootstrap, I followed the README's manual server/client instructions from
`granville/samples/HelloRpc`, using fresh writable `NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH`, and
`NUGET_PLUGINS_CACHE_PATH` directories. Both projects failed restore with:

```text
error NU1301: The local source '/tmp/forkleans-wp312-YW7Gkh/Artifacts/Release' doesn't exist.
```

In a clean checkout, bootstrap feeds the sample from its per-run temporary
`GRANVILLE_LOCAL_FEED` directory. Once the PowerShell process exits, the sample's checked-in
`nuget.config` still points at `../../../Artifacts/Release`, which is absent in the clean detached
worktree. Thus the one-command acceptance path is healthy, but the documented two-terminal
fallback is not immediately usable after that path. This is a new, reproducible onboarding issue;
the README's cache workaround does not address the missing local package source.

## Stage 5 dispositions

### Medium — manual fallback needs a persistent or documented feed handoff — fixed

Bootstrap no longer redirects `GRANVILLE_LOCAL_FEED` to a temporary directory or asks the build
pipeline to copy packages there. It leaves the packages produced by the package build in the
repository's `Artifacts/Release` directory, which is the source already selected by the checked-in
HelloRpc `nuget.config`. The README now identifies that directory as the retained feed. This keeps
the temporary isolation for package, HTTP, and plugin caches while making the documented manual
server/client commands usable after bootstrap exits.

Verification: after the fix, `pwsh granville/scripts/bootstrap.ps1` exited 0 and printed the
reliable greeting, observer callback, and completion marker. From `granville/samples/HelloRpc`, the
documented two-terminal server/client commands also passed with fresh writable NuGet caches and
the retained `Artifacts/Release` feed.

### Low — first-run package-build output remains noisy — deferred to WP3.3

The substantial nullable-reference and package-readme warning output remains. It is not a HelloRpc
failure and did not prevent the clean bootstrap from completing, but it still obscures the useful
acceptance signal for a newcomer. The round-1 disposition's WP3.3 deferral remains valid.

## Overall assessment

The primary newcomer journey — a clean checkout followed by `pwsh granville/scripts/bootstrap.ps1`
— is smooth end-to-end, and none of the round-1 bootstrap friction recurred. The new medium
post-bootstrap manual-feed issue is fixed. The only remaining concern is the intentionally deferred
build warning noise tracked under WP3.3.
