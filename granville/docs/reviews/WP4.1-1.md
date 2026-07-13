Fix commits: cf663d35b..aa034b7db

# WP4.1 Stage 2 — Validation review

**Review date:** 2026-07-13
**Scope:** the WP4.1 closure commits and the current Shooter issue documents
**Conclusion:** the fresh bot runtime path and the simple test suite are healthy, and the `GranvilleRpcGameClientService` decomposition did not reveal a dropped supported behavior. The change is not fully evidenced as closed, however: the exact published soak numbers were not reproducible, the browser/TLS claims could not be reproduced in this environment, and the browser page still contains independent watchdog/reconnect logic that the issue closure wording says was removed.

## 1. Commits and documents reviewed

The most recent commits touching the relevant paths were:

```
4e484071f docs(shooter): close WP4.1 stabilization issues
85e55d550 2026-07-13 08:38:08 fix(shooter): stabilize zone handoffs across game phases
7f6189821 2026-07-13 07:49:01 chore(shooter): retire debug-era transport logging
994850be4 2026-07-13 07:48:57 refactor(shooter): use framework connection recovery
e2bd0c3d2 build(samples): migrate RPC consumers to net10
0a6322b35 feat(rpc): isolate Orleans DI registrations
```

I read the current `granville/samples/Rpc/issues/` archive, its `README.md`, and
`granville/samples/Rpc/KNOWN-ISSUES.md`. All eight archived issue entries are marked
resolved/closed and `KNOWN-ISSUES.md` says there are no open Shooter stabilization issues.

No implementation fixes were made during this review.

## 2. Findings ranked by severity

### Medium — the closure statement that the sample watchdog/reconnect paths were removed is not true at the application level

The decomposed RPC service no longer owns the old debug-era watchdog machinery, but the
Shooter client still has independent recovery/monitoring paths:

* `granville/samples/Rpc/Shooter.Client/Pages/Game.razor:739-794` creates a two-second
  `System.Timers.Timer`, detects five seconds without a world-state update, and calls
  `RpcGameClient.ConnectAsync` to reconnect.
* `granville/samples/Rpc/Shooter.Client/Program.cs:79-81` still registers
  `ClientHeartbeatService` as both a singleton and hosted service.
* `granville/samples/Rpc/Shooter.Client.Common/Services/ClientHeartbeatService.cs:13-149`
  still runs one-second and five-second timers and reports ten-/thirty-second hang
  thresholds.

The timer callback in `Game.razor` is asynchronous, so elapsed callbacks can overlap if a
reconnect takes longer than the two-second interval. The service's lifecycle gate may
serialize some operations, but that is not equivalent to removing the page-level recovery
path. The fresh bot soak does not exercise this Blazor page/circuit code, so it cannot close
this gap. This is a closure/documentation failure and a residual risk for the original
client-hang scenario, not a demonstrated failure in the soak.

### Medium — the published soak evidence is not reproducible as written

I started a fresh AppHost instance with three bots and four ActionServers, waited for all
bots to log `entering game loop`, then measured the common 15-minute window
`2026-07-13 08:43:50`–`08:58:50` (America/Edmonton). The current `KNOWN-ISSUES.md` claims
46 transitions and 180/180 healthy samples for each bot. The fresh slice produced:

| log | healthy status samples | transitions | maximum status gap |
|---|---:|---:|---:|
| bot-0 | 179 | 11 | 6 seconds |
| bot-1 | 180 | 5 | 6 seconds |
| bot-2 | 179 | 14 | 6 seconds |
| total | 538 | 30 | — |

Every observed status sample reported `Connected: True, WorldState: True`. The 30 observed
transitions completed without a transition failure, deadlock, timeout, or eviction. The
different totals are therefore not evidence of a runtime regression, but they do mean the
specific archived acceptance evidence (46 transitions and 180 samples per bot) is an
assertion from a different run, not reproducible evidence for this current run.

### Medium — the closed browser/multi-circuit and certificate evidence could not be independently reproduced

The source supports scoped browser state: `GranvilleRpcGameClientService` and
`SignalRChatService` are registered scoped in `Shooter.Client/Program.cs:104-129`.
However, two simultaneous headless Firefox profiles could not be made to complete a page
load in this environment. Each Firefox process timed out after 25 seconds and emitted a
`GFX1 RenderCompositorSWGL failed mapping default framebuffer` message. Disabling WebRender
and acceleration did not change the result. This is an environment/browser limitation,
not proof that the Blazor circuits are broken, but it means the claimed two-profile
verification is unverified here.

The page endpoint itself was healthy: `curl http://localhost:5200/game` returned HTTP 200,
the `Shooter Game` page, and the Blazor server markers. The normal AppHost path supplies the
silo HTTP endpoint, so this test did not exercise the HTTPS certificate path.

A strict request to the development HTTPS endpoint failed certificate validation, while
`curl -k https://localhost:7080` returned HTTP 200. The client intentionally accepts any
certificate only in Development (`Shooter.Client/Program.cs:88-102`), which is a reasonable
development workaround, but the issue-003 closure statement that the development
certificate path was exercised was not reproduced by the fresh soak or by the available
browser test. `Game.razor:1317` also retains an HTTPS default for its standalone
`SiloUrl` lookup, so that path needs an actual browser/certificate test before the SSL issue
can be considered fully evidenced.

### Low — the simple test gate is green with writable local NuGet caches, but the literal command is host-permission sensitive

From `granville/samples/Rpc/test`, the requested command was run. With the execution
environment's default cache locations it stopped before executing tests because the
pre-existing package path under `/home/jared/.nuget/packages` and then the NuGet HTTP cache
were not writable. Re-running the same command with writable isolated caches:

```
NUGET_PACKAGES=/tmp/forkleans-nuget \
NUGET_HTTP_CACHE_PATH=/tmp/forkleans-nuget-http \
bash run-tests.sh --simple
```

completed with exit code 0: 8 passed, 0 failed, in 0.780 seconds. The eight passing tests
were the chat parser, authoritative snapshot, log analyzer, non-overlapping polling,
zone-strategy routing, transition-coordinator overlap rejection, boundary-jitter policy,
and previous-zone return policy tests. The gate is therefore green; the cache variables are
needed for this restricted host and should be part of any reproducibility instructions for
the same environment.

## 3. Fresh soak and signature scan

The AppHost was run as a new process with `BotCount=3` and
`InitialActionServerCount=4`. The measured slice was made from the three bot logs only after
all bots entered their game loops. The bots continued to report healthy status after the
window as well.

The following signatures were searched in the measured slice; every count was zero:

| signature family | count |
|---|---:|
| `SignalR connection closed` | 0 |
| SignalR lost/reconnect/reconnecting messages | 0 |
| `MissingMethodException` | 0 |
| RPC request timeout / `System.TimeoutException` | 0 |
| player eviction / evicted | 0 |
| `PROLONGED_MISMATCH` | 0 |
| transition failed/failure | 0 |
| SSL connection failure / `UntrustedRoot` | 0 |
| failed send | 0 |
| error/critical/exception lines | 0 |

Expected game-restart, victory-pause, and zone-transition messages were present. The scan
therefore supports closure of the bot-observable portions of issues 001, 002, 004, and the
historical bot/SignalR/zone-deadlock duplicates. It does not validate browser-only claims.

## 4. Issue-by-issue disposition

* **001 — client hang:** Bot polling was continuously healthy and the new sequential polling
  and framework recovery path survived the fresh window. Not fully closed at the stated
  scope because the page-level monitor/reconnect and heartbeat timers remain, and the
  exact archived sample count was not reproduced.
* **002 — SignalR disconnection:** No SignalR-close, reconnect, missing-method, or failed-send
  signature appeared in the fresh measured slice. The bot-observable closure is supported.
* **003 — SSL/certificate:** The Development-only permissive handler exists, but strict TLS
  validation still fails for the local development certificate and the browser test did not
  complete. The closure evidence is not independently reproducible; mark as unverified
  rather than fully confirmed.
* **004 — RPC timeout/zone deadlock:** No RPC timeout, prolonged mismatch, transition
  failure, or eviction appeared. Thirty live transitions completed with healthy world state.
  The behavioral closure is supported, although the old 46-transition evidence is not
  reproduced.
* **005 — multi-browser state contamination:** Scoped registrations and per-instance client
  state are present. The endpoint responds correctly, but the two simultaneous Firefox
  circuits could not be exercised, so the claimed browser-level proof remains unverified.
* **Bot connection failures:** No post-readiness connection failure appeared in the measured
  slice. Supported for the fresh bot run.
* **SignalR connection closures:** No matching closure/loss/reconnect signature appeared.
  Supported for the fresh bot run; this is duplicate coverage of issue 002.
* **Zone transition deadlock:** Thirty transitions completed, with no mismatch, timeout,
  deadlock, or eviction signature. Supported for the fresh bot run; the published numeric
  baseline remains stale/unreproduced.

## 5. `GranvilleRpcGameClientService` decomposition behavior audit

I compared the pre-decomposition service at `994850be4^` with the current service and its
new helper classes, including call sites and the observer/server contracts. The current
service preserves the prior public event/property surface: connection and server-change
events; connection, transition, player/session, zone, block, and transport state; player
input, zone statistics, available-zone, adjacent-entity, scout-alert, FPS, game-over,
restart, victory-pause, chat, network-statistics, transition, connect, disconnect, and
dispose operations.

The important behavior paths are still present:

* `GameClientPollingLoop` performs sequential world-state polling. The current service keeps
  the 33 ms poll cadence, request timeout handling, sequence guard, game-phase checks, and
  adjacent-entity merge.
* `GameObserver` still forwards zone statistics, available zones, adjacent entities,
  scout alerts, victory pauses, game-over/restart, chat, and network statistics.
* `SendPlayerInput` and `SendPlayerInputEx` remain one-way RPC calls, and both bot and game
  page call sites still use the extended input method.
* `GamePhaseSynchronizer`, `ZoneTransitionPolicy`, `ZoneTransitionCoordinator`, and
  `ShooterZoneDetectionStrategy` preserve serialized transitions, phase-aware routing,
  committed-zone policy, authoritative target selection, unsubscribe/subscribe ordering,
  rollback, and framework-managed reconnection.
* Startup still connects the indexed ActionServer routes, configures a three-second client
  request timeout, and restores player/subscription state after a framework connection
  recovery.

The fresh 30-transition run is behavioral evidence for the polling/transition path, and the
simple tests cover the non-overlapping polling and transition-policy/coordinator invariants.
I found no demonstrated dropped supported functionality in the decomposition. The residual
watchdog/page-monitor finding above is an application-level closure-scope issue, not a
missing method or event in the decomposed RPC service.

## Final assessment

The runtime bot path is substantially healthier: the fresh 15-minute slice stayed connected,
maintained world state, completed 30 transitions, and produced none of the historical failure
signatures. The simple test suite is green when run with writable package/cache locations, and
the service decomposition retains the audited behavior surface.

This stage should not be treated as a clean confirmation of every closed issue. Issue 001's
“watchdogs removed” wording is contradicted by remaining page/client timers; issues 003 and
005 lack reproducible browser evidence in this environment; and the exact `KNOWN-ISSUES.md`
soak counts are not reproducible. Those are the findings that should remain visible in the
release/closure record.

## 6. Fix-pass dispositions (2026-07-13)

### Finding 1 — competing application watchdog/reconnect paths: fixed

Confirmed before editing. `Game.razor` still had a two-second asynchronous timer which could call
`ConnectAsync`, and `ClientHeartbeatService` was still registered as a hosted singleton. The fix
deleted both paths so Granville RPC's `ConnectionStateChanged` recovery is the sole connection
owner. `Browser_client_does_not_own_competing_recovery_watchdogs` is a regression guard which fails
against the pre-fix source. The initial auto-join retry remains intentionally: it retries an initial
user join and does not compete with recovery after a connection has been established.

### Finding 2 — exact soak numbers presented as reproducible acceptance evidence: fixed

Confirmed as a documentation/reproducibility defect, not a runtime failure. A third fresh soak was
measured before any fix from `2026-07-13 09:11:35` through `09:26:35` (America/Edmonton): bot status
counts were 179/180/180, transition counts were 17/12/15 (44 total), maximum status gaps were
5.02/5.03/5.02 seconds, and all failure-signature counts were zero. The different transition totals
across implementation (46), validation (30), and fix-pass (44) runs follow from randomized bot
movement; an exact count is not a behavioral invariant.

`scripts/verify-soak.ps1` now performs the windowing, per-bot health/transition checks, maximum-gap
calculation, and historical-signature scan. `KNOWN-ISSUES.md` and the affected issue records now
separate observed counts from the repeatable acceptance criteria.

### Finding 3 — browser/multi-circuit and development-certificate evidence: rejected

The validator's environment failure was independently rechecked before editing and did not recur.
Two isolated Firefox profiles first loaded `/game` concurrently. A stronger Playwright check then
joined two persistent Chromium profiles concurrently: both reached the game layout without browser
console errors, received distinct player ids (`50d2342a-...` and `1389dffd-...`) and distinct scoped
RPC service instances (`52897538` and `19386010`), and connected independently to
`https://localhost:7080/gamehub`. The client log contained no `UntrustedRoot` or SSL failure. Strict
`curl` still rejected that self-signed endpoint while `curl -k` returned HTTP 200, demonstrating
that the success came from the Development-only application handler rather than machine-wide trust.

Issues 003 and 005 remain closed. Their evidence text was strengthened to describe the actual join
and HTTPS handshake rather than merely saying that two pages loaded. No product fix was warranted.

### Finding 4 — literal simple-test command depends on writable host caches: fixed

Confirmed before editing: the literal `bash run-tests.sh --simple` failed restoring into the
read-only `/home/jared/.nuget/packages` cache. `run-tests.sh` now preserves explicitly configured
NuGet paths and automatically selects stable temporary package/HTTP caches only when the defaults
are unwritable. The literal command now exits 0 with 9 passed and 0 failed; callers no longer need
environment-specific cache instructions.
