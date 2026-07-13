# Shooter RPC sample issue archive

All recorded Shooter issues were re-tested against the net10.0, stock-Orleans 10.2.1,
Granville.Rpc 10.2.1.3 sample on 2026-07-13. There are no active issues in this archive.

| Issue | Current status | Closure evidence |
| --- | --- | --- |
| [001 client hang](./001-client-hang/README.md) | Resolved | Sequential polling and true one-way input; 15-minute soak had continuous status output |
| [002 SignalR disconnection](./002-signalr-disconnection/README.md) | Resolved | Correct silo hub endpoint and UFX 10.1.0; no reconnect/close in soak |
| [003 SSL certificate](./003-ssl-certificate-resolved/README.md) | Resolved | Development-only certificate handling; two independent browser profiles |
| [004 RPC timeout / zone deadlock](./004-rpc-timeout-zone-deadlock/README.md) | Resolved | Repeated live transitions without RPC timeout or prolonged mismatch |
| [005 multi-browser support](./005-multi-browser-support/README.md) | Resolved | Scoped client/chat services and two simultaneous Blazor circuits |
| [Bot connection failures](./bot-connection-failures/README.md) | Resolved | WP1.4 readiness; all three bots entered the game loop |
| [SignalR connection closures](./signalr-connection-closures/README.md) | Resolved | Duplicate historical symptom of 002; clean soak |
| [Zone transition deadlock](./zone-transition-deadlock/README.md) | Resolved | Framework routing plus serialized application handoff; clean soak |

The implementation, validation, and fix-pass soaks each measured a fresh 15-minute window after all
three bots entered their game loops. Their randomized transition and edge-sample totals differ, but
all satisfy the same health, status-gap, transition, and failure-signature invariants. Generated logs
under `logs/` are not committed. See [KNOWN-ISSUES.md](../KNOWN-ISSUES.md) for the repeatable verifier
and acceptance criteria.
