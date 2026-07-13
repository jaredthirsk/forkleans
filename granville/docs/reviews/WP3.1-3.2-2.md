Fix commits: 62fbe1a21..6c5114080
**Status: done.** Fresh clean-worktree bootstrap and ordered manual fallback passed; only WP3.3 warning noise remains.

# WP3.1-3.2 validation — newcomer bootstrap and HelloRpc review, round 2

Date: 2026-07-13

## Result

The fresh verification completed end-to-end. I preserved the shared checkout's unrelated edits
and deletions and created a clean detached worktree at the final implementation commit
(`107a18e62`), then ran only:

```text
pwsh granville/scripts/bootstrap.ps1
```

The clean worktree reported no tracked changes before bootstrap. The environment had PowerShell
7.6.3 and .NET SDK 10.0.301. Bootstrap built the Granville packages into the retained
`Artifacts/Release` feed, built the three HelloRpc projects, started the server, ran the client,
and returned status 0. The acceptance output included:

```text
[4/4] HelloRpc completed successfully.
Hello, developer! (reliable)
Observer callback: pulse 1 (unreliable method)
```

The server and client shut down cleanly. The visible end-to-end experience for the one-command
path was successful, and the round-1 bootstrap blockers did not recur.

## Round-1 findings rechecked, in order

1. **Dirty worktree — disputed / not a product friction point.** The shared checkout remains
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

9. **Read-only NuGet caches — fixed for the tested paths.** The README explains bootstrap's
   temporary package, HTTP-cache, and plugin-cache directories and documents PowerShell overrides
   for manual runs. Bootstrap succeeded with isolated writable caches, and the ordered manual
   fallback succeeded with fresh writable cache directories.

10. **Sample size and code quality — confirmed.** The checked-in HelloRpc sample remains small and
   instructive: 264 lines across its source, project, solution, package, config, and README files;
   the three C# files total 127 lines. It demonstrates reliable and unreliable calls, an observer,
    keyed RPC DI, generated contracts, and deterministic cleanup. I found no TODO/FIXME markers,
    commented-out experiments, debug dumps, or other obvious debugging cruft.

## Round-2 finding reverified

### Medium — README manual commands after a clean bootstrap — fixed

The prior round found that, after bootstrap, the README's manual server/client instructions from
`granville/samples/HelloRpc` failed restore because the temporary local feed had already been
removed. The final fix was checked in before this verification. Using fresh writable
`NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH`, and `NUGET_PLUGINS_CACHE_PATH` directories, I started
the documented server command in one terminal, waited for it to finish its first build and report
that it was listening, then started the documented client command in the second terminal. Both
commands used the retained `Artifacts/Release` source and the client exited 0 with:

```text
Hello, developer! (reliable)
Observer callback: pulse 1 (unreliable method)
```

The `nuget.config` source resolved to `../../../Artifacts/Release`, which existed and contained the
packages produced by bootstrap. The prior NU1301 feed friction did not recur. Starting both
first-run `dotnet run` commands simultaneously can race while they generate the shared Debug
outputs, but that is distinct from the documented ordered two-terminal sequence tested here.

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
ordered documented two-terminal server/client commands also exited successfully with fresh
writable NuGet caches and the retained `Artifacts/Release` feed.

### Low — first-run package-build output remains noisy — deferred to WP3.3

The substantial nullable-reference and package-readme warning output remains. It is not a HelloRpc
failure and did not prevent the clean bootstrap from completing, but it still obscures the useful
acceptance signal for a newcomer. The round-1 disposition's WP3.3 deferral remains valid.

## Final-fix diff inspection

The recorded range contains exactly two commits and three touched files. `62fbe1a21` removes the
temporary `GRANVILLE_LOCAL_FEED` override and changes bootstrap to retain packages in
`Artifacts/Release` by passing `SetupLocalFeed = $false`. `6c5114080` updates the HelloRpc README
to describe that retained feed and adds the matching explanatory comment to `nuget.config`. The
range has no whitespace errors and no unrelated source changes.

## Overall assessment

The primary newcomer journey — a clean checkout followed by `pwsh granville/scripts/bootstrap.ps1`
— is smooth end-to-end, and the ordered post-bootstrap manual fallback now works from the retained
feed. The only remaining concern is the intentionally deferred build warning noise tracked under
WP3.3.
