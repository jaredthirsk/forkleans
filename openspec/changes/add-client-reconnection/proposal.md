# Change: Client connection resilience (automatic reconnection)

## Why

Connection loss is terminal for a Granville RPC client today: `OutsideRpcClient.OnConnectionClosed`
tears the connection down and ends at `// TODO: Implement reconnection logic if needed`
(`src/Rpc/Orleans.Rpc.Client/OutsideRpcClient.cs:655`). For a UDP game library, transient loss is
the normal case (WiFi blips, NAT rebinding, server restarts), so every consumer must hand-roll a
reconnect layer. The Shooter sample's 4,285-line `GranvilleRpcGameClientService.cs` is largely that
layer: a backoff engine (`ConnectionResilienceManager`), heartbeat probes, three watchdog timers,
reflection-based `IsConnected` sniffing, and string-matched exception detection
(`ex.Message.Contains("Not connected")`) — plus a latent bug where its observer subscription is
never re-established after a reconnect, silently degrading push updates to polling.

This is ROADMAP item 1.3, sourced from CRITICAL-REVIEW-2026-07 decision D4.

## What Changes

- **Connection state machine + events.** Per-server connection state
  (`Connecting → Connected → Reconnecting → Connected | Failed`, plus `Closed` for deliberate
  shutdown), exposed as a `ConnectionStateChanged` event and state accessors on `IRpcClient`.
- **Automatic reconnection.** When an established connection is lost, the client reconnects with
  exponential backoff + jitter (new transport, full handshake, contract re-validation, manifest
  refresh, zone-mapping refresh). Configured via `RpcClientOptions.Reconnection`
  (enabled by default). *Behavior change:* clients previously stayed dead after connection loss;
  they now reconnect automatically.
- **Fail-fast in-flight semantics.** Requests pending on a lost connection — and new requests
  routed to a connection that is `Reconnecting` — fail promptly with a new typed
  `RpcConnectionLostException` instead of waiting out their full request timeout or silently
  falling back to an arbitrary other connection. Connection-lost failures are never auto-retried,
  even when `MaxRetryAttempts > 0` (see design.md for the fail-fast rationale). Active
  `IAsyncEnumerable` operations on the lost connection fault with the same exception instead of
  hanging forever.
- **Re-registration semantics (defined, not transparent).** The framework does not replay observer
  registrations or other server-side per-connection state — grain observers are not currently
  supported in RPC mode at all (`RpcClusterClient.CreateObjectReference(IGrainObserver)` throws
  `NotSupportedException`, and the client's receive path has no case for server-initiated
  requests), and app-level subscriptions such as the Shooter's `Subscribe(observerRef)` grain call
  are invisible to the framework. Instead the `Connected` state event carries
  `IsReconnection = true` and fires only after the handshake and manifest are ready, giving
  applications a single reliable hook to re-register.
- **Zone-aware interaction.** While a connection is `Reconnecting`, its zone→server mappings and
  server manifest are retained so zone-targeted requests fail fast rather than misrouting to a
  different zone's server via the first-available fallback; on `Failed` they are removed; on
  successful reconnect they are refreshed from the new handshake ack.
- **Transport knob.** `LiteNetLibOptions.DisconnectTimeoutMs` (wired to
  `NetManager.DisconnectTimeout`) so disconnect-detection latency for silent UDP loss is
  configurable (LiteNetLib's default is 5000 ms).

## Impact

- Affected specs: `rpc-client-resilience` (new capability)
- Affected code:
  - `src/Rpc/Orleans.Rpc.Abstractions/`: new `RpcConnectionState`, `RpcConnectionStateChangedEventArgs`,
    `RpcConnectionLostException`, `RpcReconnectionOptions` (on `RpcClientOptions`)
  - `src/Rpc/Orleans.Rpc.Client/OutsideRpcClient.cs`: state tracking, reconnect engine,
    pending-request fail-fast (per-server association), stream faulting
  - `src/Rpc/Orleans.Rpc.Client/RpcConnectionManager.cs`: retain-vs-remove behavior during reconnection
  - `src/Rpc/Orleans.Rpc.Client/RpcAsyncEnumerableManager.cs`: per-server stream association + faulting
  - `src/Rpc/Orleans.Rpc.Client/IRpcClient.cs`, `RpcClusterClient.cs`: public event/state surface
  - `src/Rpc/Orleans.Rpc.Transport.LiteNetLib/`: `DisconnectTimeoutMs` option
  - `test/Rpc/Orleans.Rpc.Tests/`: new `ReconnectionTests` (server kill/restart, fail-fast,
    exhaustion→Failed, deliberate stop) and `UdpDropReconnectionTests` (UDP blackhole via in-test proxy)
- No upstream Orleans files are touched; all changes are under `/src/Rpc/`.

## Shooter code made deletable by this change

Once the Shooter client consumes these framework capabilities (Phase 4 work, not part of this
change), the following becomes deletable from `granville/samples/Rpc/Shooter.Client.Common/`:

- `ConnectionResilienceManager.cs` (entire class — backoff engine, superseded by framework reconnection)
- `GranvilleRpcGameClientService.cs`: `AttemptReconnection` (~1592–1622), `RecoverFromBrokenConnection`
  (~1624–1649), `TestAndRestoreConnection` (~1903–1968), `SendHeartbeat` + heartbeat timer
  (~1460–1510), `CheckPollingHealth` watchdog + timer hot-swap (~1512–1590), the stale-world-state /
  reflected-`IsConnected` / consecutive-failure reconnect triggers inside `PollWorldState`
  (~1104–1155, ~1420–1452), and the string-matched disconnect detection
  (`ex.Message.Contains("Not connected")`)
- `RobustTimerManager.cs`: the transition pause/resume and stuck-timer supervision that exist to
  babysit the poll/heartbeat timers
- Partially: `ForceZoneTransition`'s "connection is wedged, force a fresh connect" half; the
  connection-lifecycle mechanics of the pre-established-connection pool (~2865–3395). The
  app-specific parts stay: silo-authoritative zone lookup, transition debouncing/hysteresis, and
  the distance policy for which neighbor zones to pre-warm.
- The observer `Subscribe` block (~545–576) gains a correct re-subscription point (the
  `IsReconnection` event), fixing the latent silent-push-loss bug.
