# Shooter current known issues

As of 2026-07-13, there are no known open Shooter stabilization issues. Historical reports and
their current-bit closure evidence are retained in [`issues/`](./issues/README.md).

## WP4.1 verification baseline

- Target: .NET 10, stock `Microsoft.Orleans.*` 10.2.1, `Granville.Rpc.*` 10.2.1.3.
- Every Shooter project targets `net10.0`; restore resolves stock Orleans 10.2.1 and freshly
  packed `Granville.Rpc.*` 10.2.1.3 (the temporary WP2.1b TFM guard was retired by WP3.3).
- `dotnet build GranvilleSamples.sln --no-restore` passes with no warnings or errors.
- `test/run-tests.sh --simple` passes all eight tests.
- A three-bot/four-ActionServer soak ran for 15 measured minutes after every bot entered its game
  loop. Every bot retained `Connected: True` and `WorldState: True`; transitions and game restarts
  continued through 46 zone transitions; each bot produced 180/180 healthy status samples with a
  maximum six-second gap. The measured log slice contained zero hangs, deadlocks, RPC request
  timeouts, transition failures, player evictions, SignalR losses, or missing-method errors.
- Two simultaneous headless Firefox profiles loaded `/game` to exercise independent scoped Blazor
  circuits and the development-certificate path.

## Reproducing the gates

From `granville/samples/Rpc/test`:

```bash
bash run-tests.sh --simple
```

For the soak, start `Shooter.AppHost` with `BotCount=3` and `InitialActionServerCount=4`, wait until
all three bot logs contain `entering game loop`, then measure the next 15 minutes. Search only that
window so expected readiness retries before the gate do not produce false positives.

The WP4.1 acceptance window was `2026-07-13 08:18:54`–`08:33:54`
(America/Edmonton). Generated logs under `logs/` are not committed.

## Historical fork issue

The former `KNOWN-ISSUES.md` described Orleans 9.1.2 duplicate source generation and fork-era
file swapping. WP3.3 retired that pipeline; the historical note remains under
`granville/historical/build-target-variants/samples-rpc/KNOWN-ISSUES.md` and is not applicable to
the current stock-Orleans package graph.
