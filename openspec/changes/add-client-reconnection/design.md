# Design — Client connection resilience

## Context

`OutsideRpcClient` manages one `RpcConnection` (transport + endpoint wrapper) per server via
`RpcConnectionManager`, which also owns zone→server mappings used for zone-targeted routing.
Connection loss currently removes the connection, its zone mappings, and the server's manifest,
and abandons pending requests to their timeouts. Requirements were extracted from the Shooter
client's hand-rolled resilience layer (see proposal); constraints from CLAUDE.md: keyed-DI
coexistence with Orleans, no changes to upstream Orleans files, Orleans patterns (post-constructor
service resolution) where applicable.

## Goals / Non-Goals

- Goals: automatic per-server reconnection; precise, typed failure semantics for in-flight and
  new work during an outage; a real connection state machine with events; correct interaction
  with zone-aware routing; tests that kill/restart a server and blackhole UDP.
- Non-Goals:
  - Grain observer support or transparent observer re-registration (observers do not work over
    RPC today — separate capability if ever built).
  - Request queuing/replay across reconnects (explicitly rejected, below).
  - Warm neighbor-connection pooling / multiplexer changes (`RpcClientMultiplexer` sits above
    per-client reconnection and is unaffected; Shooter's pre-warm *policy* stays app-side).
  - Application-level heartbeats: both transports already provide liveness detection
    (LiteNetLib ping/disconnect-timeout, Ruffles heartbeat), which surfaces as
    `ConnectionClosed`; the framework only needs to react to it, not duplicate it.
  - Server-side changes. A reconnect is a brand-new connection from the server's perspective;
    server-side per-connection state (e.g. PSK-authenticated identity) is re-established by the
    normal connection path.

## Decisions

- **Fail-fast for in-flight requests (not retry/replay).** Requests pending on a lost connection
  complete exceptionally with `RpcConnectionLostException`, immediately. Rationale:
  1. Replay silently converts every grain method to at-least-once execution. The codebase already
     treats this as opt-in-only (`RpcClientOptions.MaxRetryAttempts` defaults to 0 for exactly
     this reason); replaying across a reconnect would be a bigger version of the same hazard with
     no opt-out story for the requests already in flight.
  2. The target workload is latency-sensitive game traffic. A request replayed after seconds of
     backoff is usually stale (position updates, input); delivering it late is worse than a
     prompt, typed failure the app can handle.
  3. Server-side per-connection state (authenticated identity, connection context) is gone after
     a reconnect. Transparent replay would paper over a semantic boundary that applications must
     observe anyway (re-auth, re-subscribe).
  4. A typed exception is the contract the Shooter had to fake with string matching
     (`ex.Message.Contains("Not connected")`). Fail-fast + `RpcConnectionLostException` +
     the `Connected(IsReconnection)` event is a complete, composable primitive; retry policy
     belongs to the caller who knows which calls are idempotent.
  Connection-lost failures are excluded from the existing timeout-retry loop by construction
  (it catches only `TimeoutException`).
- **Reconnection engages only for previously-established connections.** Initial
  `ConnectToServerAsync` failures still propagate to the caller (`StartAsync` fails fast).
  "Cannot reach the server at startup" is a configuration/availability problem the app must see;
  silent background retry there would turn misconfiguration into an invisible hang. (The Shooter's
  own layer made the same distinction.)
- **State machine lives in `OutsideRpcClient`, keyed by serverId — not in `RpcConnection`.**
  A reconnect replaces the `RpcConnection` object (transports are single-use: LiteNetLib's client
  transport throws if `ConnectAsync` is called twice), so state must survive object replacement.
  A per-server entry tracks state, attempt count, and the reconnect loop's CTS. Single-writer
  discipline per server: one reconnect loop at a time, guarded by the entry.
- **`Closed` state added to the requested four.** `Connecting/Connected/Reconnecting/Failed`
  cannot distinguish "I called StopAsync" from "the network died"; consumers (UI) need that
  distinction, and the Shooter tracked it manually. Deliberate shutdown transitions to `Closed`
  and never raises `Reconnecting`/`Failed`.
- **Retain zone mappings + manifest while `Reconnecting`; drop them on `Failed`.** Today
  `GetConnectionForRequest` falls back to the first available connection when a zone has no
  mapping — during an outage that would silently send zone-targeted traffic to the wrong zone's
  server. Retaining the mapping makes such requests resolve to the reconnecting connection and
  fail fast with the typed exception. Retaining the manifest keeps existing grain references
  valid across the blip (they fail fast at call time instead of failing manifest resolution).
  `Failed`/`Closed` restore today's cleanup (mappings and manifest removed).
- **Backoff formula:** `delay(n) = min(MaxDelayMs, InitialDelayMs * BackoffMultiplier^(n-1))`,
  then multiplied by a uniform random factor in `[1 - JitterFactor, 1 + JitterFactor]`.
  Defaults: initial 500 ms, multiplier 2.0, max 30 s, jitter 0.2, max attempts 10 (≈4 min of
  trying; `-1` = retry forever). Defaults informed by the Shooter's constants (1 s / ×1.5 / 30 s /
  10 attempts, no jitter) tightened for faster first recovery.
- **Pending-request association.** `_pendingRequests` values gain the serverId chosen at send
  time (the connection is resolved before registration), so a loss sweeps exactly the requests
  on that connection. Same for async-enumerable operations: the router records
  streamId→serverId when it picks the connection, and connection loss faults exactly those
  streams' channels.
- **Event delivery.** Events fire on background threads (transport callbacks / reconnect loop);
  handler exceptions are caught and logged; handlers must not block. The `Connected` event with
  `IsReconnection = true` fires only after handshake ack validation and manifest update complete,
  so a handler can immediately issue grain calls (e.g. re-subscribe observers).
- **New public surface on `IRpcClient`** (`ConnectionStateChanged` event + state accessor)
  rather than a new injectable service: consumers already hold `IRpcClient`/keyed
  `IClusterClient`, and adding members to the fork-owned interface is non-breaking for callers.

## Risks / Trade-offs

- **Auto-reconnect on by default changes behavior.** Mitigation: `Reconnection.Enabled = false`
  restores today's terminal-loss behavior (loss → `Failed` immediately, full cleanup).
- **A `Reconnecting` entry makes `IsInitialized`/`EnsureConnected` count a dead connection as
  "a connection".** Requests still fail fast with the typed exception rather than the generic
  "not connected to any servers", which is the more accurate signal during an outage.
- **Handshake-ack path is shared between initial connect and reconnect.** The per-server
  `_handshakeCompletions` slot assumes one connect in flight per serverId; the per-server
  single-loop guard preserves that invariant.
- **Timing-based tests (UDP blackhole) can flake.** Mitigation: configurable
  `DisconnectTimeoutMs`, generous assertion windows, event-driven waits (`TaskCompletionSource`)
  instead of polling sleeps.

## Migration Plan

Purely additive + default-on reconnection. Apps that relied on terminal loss (none known; the
Shooter worked around it) set `Reconnection.Enabled = false`. Rollback = revert the change; no
persistent state involved.

## Open Questions

- None blocking. Follow-ups deliberately deferred: observer support over RPC (would make
  automatic observer re-registration possible), warm-pool/multiplexer integration (Phase 4),
  and ROADMAP 1.8's decision on the async-enumerable path (this change only makes existing
  streams fail fast instead of hanging).
