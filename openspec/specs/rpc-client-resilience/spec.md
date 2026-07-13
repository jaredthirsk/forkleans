# rpc-client-resilience Specification

## Purpose
Define the client-side connection resilience contract for Granville RPC: the per-server
connection state model and its events, automatic reconnection policy, the fate of in-flight
and new work during an outage, the application re-registration hook, and the interaction with
zone-aware routing. Established by change `add-client-reconnection` (ROADMAP 1.3 /
critical-review D4); amended by its validation-1 fix pass.
## Requirements
### Requirement: Connection State Model

The RPC client SHALL track a state per configured server connection, with the states
`Connecting`, `Connected`, `Reconnecting`, `Failed`, and `Closed`, and SHALL raise a
`ConnectionStateChanged` event on every transition. The event arguments SHALL identify the
server (serverId and endpoint), the previous and new state, the reconnect attempt number where
applicable, the triggering exception where one exists, and — for transitions to `Connected` —
whether the connection is a reconnection (`IsReconnection`). The current state of each connection
SHALL be queryable from `IRpcClient`. Event handlers are invoked synchronously from framework
threads — transport callbacks, the reconnection loop, or (for the initial connection) the thread
running `StartAsync` — so handlers MUST NOT block; a handler exception SHALL be caught and
logged and SHALL NOT disrupt client operation.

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
  is raised for it — including when the stop lands while a reconnect attempt is in flight
  (the stop waits for reconnection activity to cease before the `Closed` transitions, so no
  state event trails the shutdown)

### Requirement: Automatic Reconnection with Exponential Backoff and Jitter

The client SHALL automatically attempt to reconnect to the same endpoint when an established
connection is lost and reconnection is enabled (`RpcClientOptions.Reconnection.Enabled`,
default `true`). The delay before attempt *n* SHALL be
`min(MaxDelayMs, InitialDelayMs × BackoffMultiplier^(n-1))` multiplied by a uniform random jitter
factor in `[1 − JitterFactor, 1 + JitterFactor]`. Defaults: `InitialDelayMs = 500`,
`BackoffMultiplier = 2.0`, `MaxDelayMs = 30000`, `JitterFactor = 0.2`, `MaxAttempts = 10`
(`-1` = unlimited). Each attempt SHALL perform a full connection sequence: new transport,
handshake, protocol/contract validation, and manifest update; each phase of the sequence
(transport connect, handshake-acknowledgment wait) SHALL be bounded by
`RpcClientOptions.ConnectionTimeoutMs`, so a half-open peer (transport reachable, handshake
never acknowledged) cannot stall an attempt beyond the configured budget. A transport-level
loss observed while an attempt is in flight SHALL fail that attempt rather than being ignored —
including a loss that arrives after handshake validation but before the transition to
`Connected`, which would otherwise leave the client `Connected` on a dead transport with no
further loss event ever arriving. At most one reconnection loop SHALL run per server at a
time. On success the connection transitions to `Connected` with `IsReconnection = true`; the
`Connected` event SHALL fire only after handshake validation and manifest update complete, so
handlers can immediately issue grain calls. When `MaxAttempts` is exhausted, the connection
transitions to `Failed` and is removed (connection entry, zone mappings, and server manifest);
the removal SHALL complete before the `Failed` transition event is raised, so a handler
observes the cleaned-up state the transition announces. Reconnection SHALL NOT engage for
initial connection attempts: `ConnectToServerAsync`/`StartAsync` failures propagate to the
caller unchanged.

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

### Requirement: Reconnection Options Are Validated at Startup

`RpcClientOptions` — including its `Reconnection` options — SHALL be validated when the client
is constructed, failing fast with a configuration error naming the offending property for
values that would silently degrade the reconnection policy: `JitterFactor` outside `[0, 1)`
(at 1.0 or above the computed delays collapse to zero — a self-inflicted reconnect storm),
`BackoffMultiplier` below 1.0, negative delays, non-positive timeouts, and `MaxAttempts`
values other than `-1` (unlimited) or a positive count (disable reconnection via `Enabled`,
not `MaxAttempts = 0`). A backoff computation that overflows at extreme attempt counts SHALL
saturate at `MaxDelayMs` rather than fault the reconnection loop.

#### Scenario: Invalid jitter factor fails fast

- **WHEN** the client is built with `Reconnection.JitterFactor = 1.5`
- **THEN** client construction fails with a configuration error identifying `JitterFactor`
  and its valid range, before any connection is attempted

### Requirement: Application Re-Registration Hook After Reconnect

The framework SHALL transparently re-establish framework-owned observer address registrations on a
replacement connection: every reconnect handshake SHALL carry a snapshot of the client's live
object-directory ids, and the server SHALL validate and bind those ids to the new connection before
acknowledging the handshake. Therefore an application SHALL NOT need to recreate observer references
or re-register their addressability after a transient transport loss where the server process,
activation, and application subscription state survived.

The framework SHALL NOT replay opaque application-level subscription grain calls or async-enumerable
streams. If a server restart or activation loss discarded a grain's subscription collection, the
application SHALL call `Subscribe` again from or after `Connected(IsReconnection = true)`; if a
stream was interrupted, the application SHALL restart enumeration. The event SHALL fire exactly once
per successful reconnect after handshake validation, manifest update, observer address replay, and
zone refresh complete, and grain calls made from or after the handler SHALL use the new connection.

#### Scenario: Observer addressability resumes automatically after transient reconnect

- **WHEN** a client has passed a live observer reference to a grain, only the transport connection is
  lost, the server activation and its subscription collection survive, and automatic reconnection
  succeeds
- **THEN** the reconnect handshake rebinds the same observer id to the replacement connection and
  subsequent callbacks arrive without recreating the reference or calling `Subscribe` again

#### Scenario: Application re-subscribes after server state loss

- **WHEN** a server restart or activation loss discards an application subscription and the client
  later reconnects
- **THEN** the application receives `Connected` with `IsReconnection = true` and a re-subscription
  grain call made from the event handler succeeds against the reconnected server

#### Scenario: Streams remain application-restarted

- **WHEN** an async-enumerable stream's connection is lost and later reconnects
- **THEN** the framework does not replay the stream and the application restarts enumeration from
  or after the reconnection hook

### Requirement: Zone Mapping and Manifest Retention During Reconnection

While a connection is in state `Reconnecting`, the client SHALL retain that server's zone→server
mappings and its entry in the multi-server manifest, so that zone-targeted requests resolve to
the reconnecting connection and fail fast with `RpcConnectionLostException` instead of falling
back to a different zone's server, and existing grain references remain resolvable. On
transition to `Failed` or `Closed`, the mappings and manifest entry SHALL be removed. On
successful reconnection, zone mappings and the manifest SHALL be refreshed from the new
handshake acknowledgment, and zone mappings the server no longer claims SHALL be removed — a
server that restarts owning a different zone must not keep receiving its previous zone's
traffic through a stale mapping.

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

### Requirement: Zone-Targeted Requests Never Fall Back Across Zones

A zone-targeted request SHALL only ever be sent to a server mapped to that zone, whether the
target zone is explicit or comes from the configured zone-detection strategy.
When no connected server maps the target zone (because the zone's server transitioned to
`Failed` or `Closed` and its mappings were removed, or because the zone was never announced),
the request SHALL fail promptly with `RpcZoneUnavailableException`, which SHALL identify the
zone; it SHALL NOT be routed to a server that does not serve the zone. The
first-available-connection fallback applies only to zone-agnostic requests (no explicit target
zone and no zone resolved by the detection strategy). Together with the retention requirement
above this makes the outage story for a zone's traffic total: `Reconnecting` → fail fast with
`RpcConnectionLostException` via the retained placeholder; mapping removed → fail with
`RpcZoneUnavailableException`; in neither case is the request silently answered by a different
zone's server.

#### Scenario: Zone-targeted request after the zone's server failed

- **WHEN** zone Z was mapped to server S, S exhausted its reconnection attempts and
  transitioned to `Failed` (removing its zone mappings), another healthy connection to a
  different server exists, and a request targets zone Z
- **THEN** the request fails with `RpcZoneUnavailableException` identifying zone Z and is not
  executed by the other server

#### Scenario: Zone-targeted request for a zone no server announced

- **WHEN** a request targets a zone that no connected server has ever claimed
- **THEN** the request fails with `RpcZoneUnavailableException` rather than being sent to an
  arbitrary connected server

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

### Requirement: Async-Enumerable Streams Fault Promptly on Connection Loss

An active `IAsyncEnumerable<T>` enumeration whose server connection is lost SHALL fault the
consumer promptly rather than hanging: a poll in flight at the moment of loss SHALL complete
exceptionally with `RpcConnectionLostException` upon loss detection, and a poll issued while
the connection is not `Connected` (e.g. `Reconnecting`) SHALL fail immediately with
`RpcConnectionLostException`. A poll issued after a successful reconnection SHALL fault with
`EnumerationAbortedException`, because server-side enumeration state does not survive the old
connection. Streams SHALL NOT be automatically resumed or replayed across a connection loss;
restarting the enumeration is the consumer's decision (typically from the
`Connected(IsReconnection = true)` hook). This requirement supersedes the earlier caveat that
the streaming path was unreachable (WP1.3 validation-1 H3): streams are now reachable from
generated proxies, and their fault-on-loss behavior derives from the fail-fast request
semantics because every stream interaction is an ordinary correlated request.

#### Scenario: Server killed mid-stream

- **WHEN** a consumer is enumerating a stream and the server process is killed
- **THEN** the consumer's `await foreach` faults with `RpcConnectionLostException` promptly
  after loss detection, well before the configured request timeout would elapse

#### Scenario: Stream spanning a completed reconnect

- **WHEN** a consumer's stream connection is lost and automatically reconnected before the
  consumer's next poll
- **THEN** that poll faults with `EnumerationAbortedException` and re-enumerating from the same
  proxy afterwards succeeds against the reconnected server

