Fix commits: cf663d35b..aa034b7db

# WP4.1 Stage 4 — Re-validation review

**Review date:** 2026-07-13
**Scope:** the annotated WP4.1-1 review, fix commits `cf663d35b..aa034b7db`, current Shooter source and issue records, a fresh 15-minute three-bot/four-ActionServer soak, and the literal simple-test command.
**Conclusion:** all four original findings' dispositions hold. The fresh soak and simple-test gate are green, the application-owned recovery watchdogs remain removed, the soak acceptance criteria are now repeatable, the browser/TLS finding's rejection remains supported by the committed evidence and unchanged source, and the cache-sensitive test command now succeeds as written. No new finding was identified.

No implementation fixes were made during this review.

## 1. Commits and documents reviewed

The annotated review identifies the fix range:

```
cf663d35b..aa034b7db
```

The range contains:

* `cf663d35b` — remove competing recovery watchdogs
* `350ca9ace` — make stabilization gates reproducible
* `fc8ae2898` — clarify stabilization evidence
* `aa034b7db` — disposition the WP4.1-1 findings

I re-read `WP4.1-1.md`, `KNOWN-ISSUES.md`, the issue archive, the changed Shooter source, the soak verifier, the test runner, and the decomposition-related service/helper code and tests.

## 2. Original finding dispositions

### Finding 1 — competing application watchdog/reconnect paths: fixed disposition holds

The fix removed `Shooter.Client.Common/Services/ClientHeartbeatService.cs`, its registration from `Shooter.Client/Program.cs`, and the page-level `_connectionMonitorTimer`/`StartConnectionMonitoring` path from `Game.razor`. A repository search finds no remaining runtime reference to `ClientHeartbeatService`, `StartConnectionMonitoring`, or `_connectionMonitorTimer` in the current Shooter source; the test's intentional source guard is the only remaining `ClientHeartbeatService` text. The RPC service instead subscribes to `ConnectionStateChanged`; its reconnect handler restores registration and subscriptions through the framework-owned event path.

The regression test `Browser_client_does_not_own_competing_recovery_watchdogs` is present and passed in the requested simple gate. The remaining `Game.razor` timers refresh server mappings and retry an initial join while disconnected; they do not monitor an established connection or call reconnect in competition with framework recovery. This matches the disposition's stated boundary.

### Finding 2 — exact soak numbers presented as reproducible acceptance evidence: fixed disposition holds

I started a fresh AppHost with `BotCount=3` and `InitialActionServerCount=4`. The three new bot loop-entry timestamps were:

```
bot-0  2026-07-13 09:37:04.348
bot-1  2026-07-13 09:37:04.250
bot-2  2026-07-13 09:37:06.703
```

I measured the common 15-minute window `2026-07-13 09:37:06.703`–`09:52:06.703` (America/Edmonton) and ran the committed verifier:

```
pwsh ./scripts/verify-soak.ps1 \
  -StartTime '2026-07-13 09:37:06.703' \
  -EndTime '2026-07-13 09:52:06.703'
```

The verifier passed with:

| bot | status samples | healthy samples | transitions | maximum gap | failure signatures |
|---|---:|---:|---:|---:|---:|
| bot-0 | 180 | 180 | 9 | 5.02 s | 0 |
| bot-1 | 180 | 180 | 15 | 5.03 s | 0 |
| bot-2 | 179 | 179 | 11 | 5.05 s | 0 |

The varying transition and edge-sample totals are handled as observations, while the verifier enforces the repeatable invariants: every status sample is healthy, each bot makes transitions, no failure signature occurs, and the maximum status gap is at most ten seconds. This directly validates the documentation and verifier change.

### Finding 3 — browser/multi-circuit and development-certificate evidence: rejected disposition holds

The current source still registers both `GranvilleRpcGameClientService` and `SignalRChatService` as scoped services. The named `SiloClient` accepts certificates only when `builder.Environment.IsDevelopment()` is true; production retains ordinary certificate validation. The fix-pass evidence recorded in `WP4.1-1.md` and the issue documents remains consistent with that source: two persistent Chromium profiles joined independently, received distinct player/service instances, and connected to the development HTTPS SignalR endpoint without browser or client SSL errors, while strict `curl` continued to reject the self-signed certificate and `curl -k` succeeded.

There was no later source change contradicting that evidence. The fresh bot run also produced no `UntrustedRoot`, SSL failure, or SignalR loss signature in the measured window. The rejection of the validator's Firefox/environment failure as a product defect therefore still holds; no product fix was required.

### Finding 4 — literal simple-test command depends on writable host caches: fixed disposition holds

From `granville/samples/Rpc/test`, I ran the literal command without supplying cache overrides:

```
bash run-tests.sh --simple
```

The updated runner detected the read-only default cache locations, selected its stable temporary package and HTTP caches, restored successfully, and exited 0. The result was:

```
Total tests: 9
     Passed: 9
     Failed: 0
Build succeeded.
    0 Warning(s)
    0 Error(s)
```

This includes the new watchdog regression and the existing polling, snapshot, routing, transition, and log tests. Explicit `NUGET_PACKAGES` and `NUGET_HTTP_CACHE_PATH` values remain preserved by the script, so the fix does not override caller configuration.

## 3. Fresh soak signature scan

The exact measured window was checked in all generated Shooter logs, not only the three bot logs. The following signatures had zero matches in the window:

| signature family | count |
|---|---:|
| SignalR connection closed/lost/reconnect/reconnecting | 0 |
| `MissingMethodException` | 0 |
| RPC request timeout / `System.TimeoutException` | 0 |
| player eviction / `evicted` | 0 |
| `PROLONGED_MISMATCH` | 0 |
| transition failure | 0 |
| SSL connection failure / `UntrustedRoot` | 0 |
| failed send | 0 |
| error/critical/exception lines | 0 |

Expected game restart, victory-pause/game-over, chat, and zone-entry messages occurred. The repeated `[BOT_POSITION_JUMP]` warnings were associated with expected game restart/respawn messages and were followed immediately by healthy world-state/network output; they were not connection, transition, or hang failures and are not among the recorded issue signatures.

## 4. Decomposition regression audit

The current `GranvilleRpcGameClientService` and its extracted helpers still expose and exercise the behavior surface audited in WP4.1-1: sequential polling with timeout/sequence handling; observer forwarding; one-way input; phase-aware, serialized zone transitions; committed-zone routing; rollback and resubscription; indexed ActionServer startup; and framework-owned reconnection restoration.

The fresh run completed 35 observed transitions across the three bots with continuous healthy status output. The simple tests passed the non-overlapping polling, route-change, transition-coordinator, boundary-jitter, previous-zone, and authoritative-snapshot checks. I found no dropped supported behavior or regression in the decomposition.

## Final assessment

Everything verifies clean. All four original WP4.1-1 dispositions hold, the fresh 15-minute three-bot soak passed its repeatable acceptance criteria, `bash run-tests.sh --simple` passed 9/9, and no new issue was found. WP4.1 Stage 4 is complete.
