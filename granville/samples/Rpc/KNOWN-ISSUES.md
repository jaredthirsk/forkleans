# Shooter current known issues

As of 2026-07-13, there are no known open Shooter stabilization issues. Historical reports and
their current-bit closure evidence are retained in [`issues/`](./issues/README.md).

## WP4.1 verification baseline

- Target: .NET 10, stock `Microsoft.Orleans.*` 10.2.1, `Granville.Rpc.*` 10.2.1.3.
- Every Shooter project targets `net10.0`; restore resolves stock Orleans 10.2.1 and freshly
  packed `Granville.Rpc.*` 10.2.1.3 (the temporary WP2.1b TFM guard was retired by WP3.3).
- `dotnet build GranvilleSamples.sln --no-restore` passes with no warnings or errors.
- `test/run-tests.sh --simple` passes all nine tests, including the guard against application-owned
  recovery watchdogs.
- Independent three-bot/four-ActionServer soaks ran for 15 measured minutes after every bot entered
  its game loop. The implementation run observed 46 transitions and 180 healthy samples per bot;
  the validation run observed 30 transitions and 179/180/179 samples; the fix-pass run observed 44
  transitions and 179/180/180 samples. Transition and edge-sample totals vary with randomized bot
  movement and window alignment; they are observations, not acceptance thresholds. Every status
  sample in all three runs retained `Connected: True` and `WorldState: True`, with no failure
  signatures or status gap above six seconds.
- Two simultaneous persistent Chromium profiles joined `/game`, received distinct player ids and
  scoped RPC service instances, and both connected to the SignalR hub over the untrusted development
  HTTPS endpoint without browser-console or client SSL errors.

## Reproducing the gates

From `granville/samples/Rpc/test`:

```bash
bash run-tests.sh --simple
```

For the soak, start `Shooter.AppHost` with `BotCount=3` and `InitialActionServerCount=4`, wait until
all three bot logs contain `entering game loop`, then measure the next 15 minutes. Search only that
window so expected readiness retries before the gate do not produce false positives. Verify the
invariants and report that run's observed counts with:

```powershell
pwsh ./scripts/verify-soak.ps1 -StartTime '<yyyy-MM-dd HH:mm:ss>' -EndTime '<yyyy-MM-dd HH:mm:ss>'
```

The fix-pass window was `2026-07-13 09:11:35`–`09:26:35` (America/Edmonton). Generated logs under
`logs/` are not committed; the verifier makes the acceptance calculation repeatable without making
random movement counts deterministic.

## Historical fork issue

The former `KNOWN-ISSUES.md` described Orleans 9.1.2 duplicate source generation and fork-era
file swapping. WP3.3 retired that pipeline; the historical note remains under
`granville/historical/build-target-variants/samples-rpc/KNOWN-ISSUES.md` and is not applicable to
the current stock-Orleans package graph.
