# rpc-client-resilience Specification

## Purpose
TBD - created by archiving change add-client-reconnection. Update Purpose after archive.
## Requirements
### Requirement: Connection State Model

The RPC client SHALL track a state per configured server connection, with the states
`Connecting`, `Connected`, `Reconnecting`, `Failed`, and `Closed`, and SHALL raise a
`ConnectionStateChanged` event on every transition. The event arguments SHALL identify the
server (serverId and endpoint), the previous and new state, the reconnect attempt number where
applicable, the triggering exception where one exists, and — for transitions to `Connected` —
whether the connection is a reconnection (`IsReconnection`). The current state of each connection
SHALL be queryable from `IRpcClient`. Event handlers run on background threads; a handler
exception SHALL be caught and logged and SHALL NOT disrupt client operation.

#### Scenario: Initial connection lifecycle

- **WHEN** the client connects to a configured server endpoint
- **THEN** the connection transitions `Connecting` → `Connected`, raising `ConnectionStateChanged`
  for each transition, with `IsReconnection = false` on the `Connected` event

#### Scenario: Transport-level connection loss

- **WHEN** an established connection's transport reports closure (server killed, or silent UDP
  loss detected by the transport's disconnect timeout)
- **THEN** the connection transitions `Connected` → `Reconnecting` (when reconnection is enabled)
  and the event carries the triggering context

#### Scenario: Deliberate shutdown is not a failure

- **WHEN** the client is stopped via `StopAsync` or disposed
- **THEN** each connection transitions to `Closed` and no `Reconnecting` or `Failed` transition
  is raised for it

### Requirement: Automatic Reconnection with Exponential Backoff and Jitter

The client SHALL automatically attempt to reconnect to the same endpoint when an established
connection is lost and reconnection is enabled (`RpcClientOptions.Reconnection.Enabled`,
default `true`). The delay before attempt *n* SHALL be
`min(MaxDelayMs, InitialDelayMs × BackoffMultiplier^(n-1))` multiplied by a uniform random jitter
factor in `[1 − JitterFactor, 1 + JitterFactor]`. Defaults: `InitialDelayMs = 500`,
`BackoffMultiplier = 2.0`, `MaxDelayMs = 30000`, `JitterFactor = 0.2`, `MaxAttempts = 10`
(`-1` = unlimited). Each attempt SHALL perform a full connection sequence: new transport,
handshake, protocol/contract validation, and manifest update. At most one reconnection loop
SHALL run per server at a time. On success the connection transitions to `Connected` with
`IsReconnection = true`; the `Connected` event SHALL fire only after handshake validation and
manifest update complete, so handlers can immediately issue grain calls. When `MaxAttempts` is
exhausted, the connection transitions to `Failed` and is removed (connection entry, zone
mappings, and server manifest). Reconnection SHALL NOT engage for initial connection attempts:
`ConnectToServerAsync`/`StartAsync` failures propagate to the caller unchanged.

#### Scenario: Server restart mid-traffic

- **WHEN** the server process is killed while the client has an established connection and is
  issuing requests, and a server is later started again on the same endpoint
- **THEN** the client transitions `Connected` → `Reconnecting` → `Connected`
  (`IsReconnection = true`) and subsequent grain calls succeed without recreating the client
  or its grain references

#### Scenario: Reconnection attempts exhausted

- **WHEN** the server stays down for all configured `MaxAttempts` reconnect attempts
- **THEN** the connection transitions `Reconnecting` → `Failed`, its zone mappings and manifest
  are removed, and no further attempts are made for that connection

#### Scenario: Reconnection disabled

- **WHEN** `Reconnection.Enabled = false` and an established connection is lost
- **THEN** the connection transitions directly `Connected` → `Failed` with no reconnect attempts,
  and cleanup matches the exhausted case

#### Scenario: Contract mismatch on reconnect fails loudly

- **WHEN** a reconnect attempt reaches a server whose handshake fails protocol or interface
  contract validation
- **THEN** the attempt counts as failed, the connection is torn down, and the validation error is
  logged and carried on the next state-change event rather than silently retried into a
  misrouted connection

### Requirement: Fail-Fast In-Flight Request Semantics

Requests that are awaiting a response on a connection when it is lost SHALL complete
exceptionally with `RpcConnectionLostException` promptly upon loss detection, rather than
waiting out their request timeout. New requests routed to a connection whose state is not
`Connected` (e.g. `Reconnecting`) SHALL fail immediately with `RpcConnectionLostException`.
`RpcConnectionLostException` SHALL identify the server (serverId and endpoint). Connection-lost
failures SHALL NOT be automatically retried by the client, including when
`RpcClientOptions.MaxRetryAttempts` is greater than zero (the timeout-retry policy applies to
timeouts only); retry across a connection loss is the caller's decision.

#### Scenario: In-flight request at moment of disconnect

- **WHEN** a request has been sent and its response is pending, and the connection is lost
- **THEN** the caller receives `RpcConnectionLostException` promptly after loss detection,
  well before the configured request timeout would elapse

#### Scenario: Request issued during reconnection

- **WHEN** the connection to the target server is in state `Reconnecting` and a request resolves
  to it
- **THEN** the request fails immediately with `RpcConnectionLostException` and is not queued,
  delayed, or routed to a different server

#### Scenario: Connection loss is not swallowed by timeout retries

- **WHEN** `MaxRetryAttempts > 0` and a request fails with `RpcConnectionLostException`
- **THEN** the exception propagates to the caller without additional attempts

### Requirement: Async-Enumerable Operations Fault on Connection Loss

Active `IAsyncEnumerable` operations whose requests were routed to a connection SHALL be
associated with that connection's serverId, and on loss of that connection SHALL complete
exceptionally with `RpcConnectionLostException` rather than waiting indefinitely for further
items. Operations associated with other, healthy connections SHALL be unaffected.

#### Scenario: Active stream on lost connection

- **WHEN** a client is consuming an async-enumerable stream from a server and that server's
  connection is lost
- **THEN** the pending or next `MoveNextAsync` throws `RpcConnectionLostException` instead of
  hanging

### Requirement: Application Re-Registration Hook After Reconnect

The framework SHALL NOT transparently re-establish server-side per-connection state across a
reconnect — this includes observer registrations, subscriptions established via grain calls, and
async-enumerable streams (grain observers are not currently supported in RPC mode; app-level
subscriptions are opaque to the framework; server-side stream state does not survive the old
connection). Instead, the `Connected` state-change event with `IsReconnection = true` SHALL serve
as the documented re-registration hook: it fires exactly once per successful reconnect, after the
connection is fully usable, and grain calls made from or after the handler SHALL be routed over
the new connection.

#### Scenario: Application re-subscribes after reconnect

- **WHEN** an application performs a subscription-style grain call at startup and the connection
  is later lost and automatically reconnected
- **THEN** the application receives `Connected` with `IsReconnection = true` and a
  re-subscription grain call made from the event handler succeeds against the reconnected server

### Requirement: Zone Mapping and Manifest Retention During Reconnection

While a connection is in state `Reconnecting`, the client SHALL retain that server's zone→server
mappings and its entry in the multi-server manifest, so that zone-targeted requests resolve to
the reconnecting connection and fail fast with `RpcConnectionLostException` instead of falling
back to a different zone's server, and existing grain references remain resolvable. On
transition to `Failed` or `Closed`, the mappings and manifest entry SHALL be removed. On
successful reconnection, zone mappings and the manifest SHALL be refreshed from the new
handshake acknowledgment.

#### Scenario: Zone-targeted request during an outage

- **WHEN** a request targets zone Z, zone Z is mapped to server S, and S's connection is
  `Reconnecting` while another healthy connection to a different server exists
- **THEN** the request fails with `RpcConnectionLostException` and is not routed to the other
  server

#### Scenario: Zone mappings refreshed after reconnect

- **WHEN** server S's connection is reestablished and its handshake acknowledgment carries zone
  information
- **THEN** zone→server mappings and the manifest reflect the fresh handshake data and
  zone-targeted requests to S succeed again

### Requirement: Configurable Transport Disconnect Detection (LiteNetLib)

The LiteNetLib transport SHALL expose `LiteNetLibOptions.DisconnectTimeoutMs` (default 5000,
matching LiteNetLib's default) applied to the underlying `NetManager.DisconnectTimeout` on both
client and server transports, so that silent UDP loss (no traffic, no ICMP) is surfaced as a
connection-closed event — and thus a `Reconnecting` transition — within a configurable window.

#### Scenario: Silent UDP traffic loss

- **WHEN** all UDP traffic between client and server is dropped (no disconnect packet is ever
  received) and `DisconnectTimeoutMs` is configured
- **THEN** the transport raises connection-closed within approximately the configured timeout and
  the connection transitions `Connected` → `Reconnecting`

