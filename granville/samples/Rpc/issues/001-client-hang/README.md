# Issue 001: Client Hang (42-45 seconds)

## Summary
Client experiences periodic hangs lasting 42-45 seconds where the application becomes completely unresponsive. No errors are logged during the hang period.

## Status
**Resolved (re-tested 2026-07-13).**

## Current-bit verification

The old client could overlap timer callbacks and waited for replies to input calls which were
intended to be one-way. The resulting timeout/recovery loops made log inactivity look like a
42–45 second process hang. WP1.3 now owns connection recovery; WP4.1 removed the sample's
watchdogs, reconnect loops and overlapping timers, made polling sequential, and completed the
framework's one-way dispatch path.

Evidence: `run-tests.sh --simple` passes the non-overlapping polling and no-competing-watchdog
regressions. The fix-pass three-bot soak (`2026-07-13 09:11:35`–`09:26:35`) produced
179/180/180 healthy status samples with a maximum 5.03-second gap and no request timeout, hang,
deadlock, or loss of world state. The repeatable calculation is in `scripts/verify-soak.ps1`; logs
are intentionally not committed.

## Symptoms
- Client freezes for 42-45 seconds
- No log messages generated during hang
- Affects multiple components simultaneously
- Services show "log activity stopped" for 42+ seconds

## Detection
- First reported: User observation of 45-second client hang
- Automated detection: AI dev loop monitoring captured 42-second inactivity across multiple services
- Pattern: Appears to affect all components simultaneously

## Evidence

### From AI Dev Loop (2025-09-25 17:45:42)
```
[17:45:42] Log activity stopped - Source: client-1-err.log
  Potential hang detected: No logs from client-1-err.log for 42 seconds
[17:45:42] Log activity stopped - Source: client-1.log
  Potential hang detected: No logs from client-1.log for 42 seconds
[17:45:42] Log activity stopped - Source: client-2-err.log
  Potential hang detected: No logs from client-2-err.log for 42 seconds
[17:45:42] Log activity stopped - Source: client-2.log
  Potential hang detected: No logs from client-2.log for 42 seconds
```

Similar patterns observed for:
- Bot services (bot-1, bot-2)
- Silo services (silo-1, silo-2)
- ActionServer services (action-1, action-2)

## Historical monitoring

`ClientHeartbeatService` and the browser page's connection-monitor timer were diagnostic-era
workarounds. They were retired in the WP4.1 fix pass: the heartbeat only proved that a thread-pool
timer could run, while the page timer could overlap callbacks and compete with framework recovery.
Connection state now comes exclusively from Granville RPC.

### AI Dev Loop Enhanced Monitoring
- Script: `/scripts/ai-dev-loop.ps1`
- Patterns added for hang detection:
  - Operation timeouts > 10 seconds
  - Log inactivity > 30 seconds
  - Thread pool starvation
  - Deadlock conditions

## Potential Causes
1. **Thread pool starvation** - All threads blocked waiting for resources
2. **Synchronous blocking operations** - Code using `.Wait()` or `.Result`
3. **Deadlock** - Multiple threads waiting for each other
4. **GC pause** - Garbage collection causing application freeze
5. **Network timeout** - Synchronous network call with long timeout

## Next Steps
1. Capture thread dump during hang
2. Monitor GC activity during hang period
3. Profile CPU and memory usage
4. Check for synchronous operations in critical paths
5. Add more granular heartbeat logging to identify exact freeze point

## Related Issues
- [Issue 002: SignalR Disconnection](../002-signalr-disconnection/README.md) - May be related if network operations are blocking
