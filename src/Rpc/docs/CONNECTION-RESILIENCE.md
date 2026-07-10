# Connection Resilience (Client Reconnection)

Granville RPC clients automatically reconnect when an established server connection is lost
(server restart, WiFi blip, NAT rebinding, silent packet loss). This document describes the
connection state model, the fate of in-flight work, and what an application must do after a
reconnect. Spec: `openspec/specs/rpc-client-resilience/spec.md` (change `add-client-reconnection`,
ROADMAP 1.3 / critical-review D4).

## Connection state model

Each server connection moves through `RpcConnectionState`:

```
Connecting ──► Connected ──► Reconnecting ──► Connected   (IsReconnection = true)
    │              │              │
    ▼              ▼              ▼
  Failed        Closed         Failed        (attempts exhausted, or reconnection disabled)
```

- `Connecting` — initial connection attempt. Failures propagate to the caller
  (`StartAsync`/`ConnectToServerAsync`); automatic reconnection **never** engages for initial
  attempts, so a misconfigured endpoint fails loudly instead of retrying invisibly.
- `Connected` — handshake acknowledged and validated, manifest received; requests flow.
- `Reconnecting` — an established connection was lost; the client is retrying with exponential
  backoff + jitter.
- `Failed` — the connection will not come back (attempts exhausted, or
  `Reconnection.Enabled = false`). The connection, its zone mappings, and its manifest are
  removed.
- `Closed` — deliberate shutdown (`StopAsync`/dispose). Never raised as a failure and never
  triggers reconnection.

Subscribe on `IRpcClient`:

```csharp
var client = host.Services.GetRequiredService<IRpcClient>();
client.ConnectionStateChanged += (_, e) =>
{
    // e.ServerId, e.Endpoint, e.PreviousState, e.NewState, e.AttemptNumber, e.Exception
    if (e.NewState == RpcConnectionState.Connected && e.IsReconnection)
    {
        // Re-register application-level subscriptions here (see below).
    }
};
var state = client.GetConnectionState(serverId);   // or client.GetConnectionStates()
```

Handlers run on background threads and must not block; exceptions thrown by handlers are caught
and logged. While the state is `Reconnecting`, repeated `Reconnecting → Reconnecting` progress
events report each failed attempt (number + exception).

## Reconnection policy

Configured via `RpcClientOptions.Reconnection` (`RpcReconnectionOptions`):

| Option | Default | Meaning |
|---|---|---|
| `Enabled` | `true` | `false` restores terminal-loss behavior (loss → `Failed` immediately) |
| `InitialDelayMs` | 500 | delay before attempt 1 |
| `BackoffMultiplier` | 2.0 | attempt *n* waits `min(MaxDelayMs, InitialDelayMs × mult^(n−1))` |
| `MaxDelayMs` | 30000 | backoff cap |
| `JitterFactor` | 0.2 | delay × uniform `[1−j, 1+j]`, decorrelates reconnect storms |
| `MaxAttempts` | 10 | per outage; `-1` = retry forever |

Each attempt is a full connection sequence: new transport, handshake, protocol/contract
validation, manifest refresh, zone-mapping refresh. Loss detection latency for *silent* UDP loss
is the transport's disconnect timeout — configurable for LiteNetLib via
`LiteNetLibOptions.DisconnectTimeoutMs` (default 5000 ms); a graceful server shutdown is
detected immediately via its disconnect packet.

## In-flight requests fail fast — deliberately

When a connection is lost:

- Requests **awaiting a response** on it complete immediately with
  `RpcConnectionLostException` (carrying `ServerId`/`Endpoint`) instead of waiting out the
  request timeout.
- New requests **routed to it** while `Reconnecting` throw `RpcConnectionLostException`
  immediately — they are not queued, delayed, or rerouted to a different server.
- Active `IAsyncEnumerable` streams carried by it fault with `RpcConnectionLostException`
  instead of hanging.
- Connection-lost failures are **never retried automatically**, even with
  `RpcClientOptions.MaxRetryAttempts > 0` (that policy applies to timeouts only).

Why fail-fast instead of transparent replay: replay silently converts every grain method to
at-least-once execution; a request replayed seconds later is usually stale for game traffic;
and server-side per-connection state (authenticated identity, subscriptions) is gone after a
reconnect anyway. The typed exception plus the `Connected(IsReconnection)` event gives callers
a complete primitive to build the retry policy that fits their domain:

```csharp
try { await grain.DoSomething(); }
catch (RpcConnectionLostException)
{
    // idempotent call: safe to retry after the Connected event; otherwise surface to the user
}
```

## After a reconnect: re-registration is the application's job

The framework does **not** replay observer registrations, subscription grain calls, or
async-enumerable streams — the server treats a reconnect as a brand-new connection, and
application-level subscriptions are opaque to the framework. The
`Connected` event with `IsReconnection = true` fires exactly once per successful reconnect,
*after* the handshake and manifest are ready, so grain calls made from the handler are routed
over the new connection:

```csharp
client.ConnectionStateChanged += (_, e) =>
{
    if (e.NewState == RpcConnectionState.Connected && e.IsReconnection)
    {
        _ = Task.Run(() => grain.Subscribe(myObserverRef));  // don't block the handler
    }
};
```

Grain *references* remain valid across a reconnect — no need to re-`GetGrain`.

## Interaction with zone-aware routing

While a connection is `Reconnecting`, its zone→server mappings and manifest entry are
**retained**: a request targeting one of its zones fails fast with
`RpcConnectionLostException` rather than being silently rerouted to a different zone's server
by the first-available fallback (the fallback also prefers healthy connections for requests
with no zone affinity). On `Failed`/`Closed` the mappings and manifest are removed, restoring
the pre-existing "no server for zone" behavior.

## What this replaces

The Shooter sample's hand-rolled resilience layer (`ConnectionResilienceManager`, heartbeat
probes, poll watchdogs, reflection-based `IsConnected` sniffing, string-matched disconnect
detection) was the requirements source for this feature; see
`openspec/changes/add-client-reconnection/proposal.md` for the list of sample code these
framework capabilities make deletable.

## Test coverage

`test/Rpc/Orleans.Rpc.Tests/ReconnectionTests.cs` (server kill/restart mid-traffic, in-flight
fail-fast, reconnecting-window fail-fast + retry-policy bypass, attempt exhaustion, disabled
reconnection, deliberate stop) and `UdpDropReconnectionTests.cs` (silent UDP blackhole via an
in-test proxy, detection within `DisconnectTimeoutMs`, recovery when traffic resumes).
