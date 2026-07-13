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
        // Re-subscribe here only if server-side subscription state was lost (see below).
    }
};
var state = client.GetConnectionState(serverId);   // or client.GetConnectionStates()
```

Handlers are invoked synchronously from framework threads — transport callbacks, the
reconnection loop, or (for the initial connection) the thread running `StartAsync` — so they
must not block; exceptions thrown by handlers are caught and logged. While the state is
`Reconnecting`, repeated `Reconnecting → Reconnecting` progress events report each failed
attempt (number + exception).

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
validation, manifest refresh, zone-mapping refresh (mappings for zones the server no longer
claims are pruned). Each phase of an attempt — the transport connect and the wait for the
handshake acknowledgment — is bounded by `RpcClientOptions.ConnectionTimeoutMs`, so a half-open
peer (transport reachable, handshake never acknowledged) costs at most roughly twice that
budget per attempt. A transport-level loss during an attempt fails the attempt immediately.
Loss detection latency for *silent* UDP loss is the transport's disconnect timeout —
configurable for LiteNetLib via `LiteNetLibOptions.DisconnectTimeoutMs` (default 5000 ms); a
graceful server shutdown is detected immediately via its disconnect packet.

Options are validated at client construction: `JitterFactor` outside `[0, 1)`,
`BackoffMultiplier` below 1.0, negative delays, non-positive timeouts, and `MaxAttempts`
values other than `-1` or a positive count fail fast with a configuration error (disable
reconnection with `Enabled = false`, not `MaxAttempts = 0`).

## In-flight requests fail fast — deliberately

When a connection is lost:

- Requests **awaiting a response** on it complete immediately with
  `RpcConnectionLostException` (carrying `ServerId`/`Endpoint`) instead of waiting out the
  request timeout.
- New requests **routed to it** while `Reconnecting` throw `RpcConnectionLostException`
  immediately — they are not queued, delayed, or rerouted to a different server.
- Connection-lost failures are **never retried automatically**, even with
  `RpcClientOptions.MaxRetryAttempts > 0` (that policy applies to timeouts only).

> `IAsyncEnumerable` streams inherit these semantics wholesale (ROADMAP 1.8,
> openspec `rework-async-enumerable-streaming`): every stream interaction is an ordinary
> correlated request, so an in-flight poll faults promptly with
> `RpcConnectionLostException`, a poll during `Reconnecting` fails fast, and a poll after a
> completed reconnect faults with `EnumerationAbortedException` (server-side enumeration
> state does not survive the connection). Streams are never auto-resumed — re-enumerate from
> the `Connected(IsReconnection = true)` hook. See
> [ASYNC-ENUMERABLE-STREAMING.md](ASYNC-ENUMERABLE-STREAMING.md).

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

## After a reconnect: observer addresses replay; application state does not

The framework replays what it owns. Every reconnect handshake carries a snapshot of live ids from
the client's observer object directory. The server validates and binds those ids to the replacement
connection before acknowledging the handshake. If the server process, activation, and its
subscription collection survived the transport loss, existing observer references resume receiving
callbacks without another `Subscribe` call.

The framework cannot infer or replay an opaque application call such as
`grain.Subscribe(observer)`. If a server restart or activation loss discarded the subscription
collection, the application must subscribe again. Async-enumerable streams also remain
application-restarted. The `Connected` event with `IsReconnection = true` fires exactly once per
successful reconnect after observer address replay, manifest update, and zone refresh are complete,
so recovery calls made from the handler use the replacement connection:

```csharp
client.ConnectionStateChanged += (_, e) =>
{
    if (e.NewState == RpcConnectionState.Connected && e.IsReconnection)
    {
        // Required only when the server lost the activation/subscription state.
        _ = Task.Run(() => grain.Subscribe(myObserverRef));  // don't block the handler
    }
};
```

Grain references and live observer references remain valid across a reconnect—there is no need to
recreate either. See [OBSERVERS.md](OBSERVERS.md) for observer delivery and cleanup semantics.

## Interaction with zone-aware routing

While a connection is `Reconnecting`, its zone→server mappings and manifest entry are
**retained**: a request targeting one of its zones fails fast with
`RpcConnectionLostException` rather than being silently rerouted to a different zone's server
by the first-available fallback (the fallback also prefers healthy connections for requests
with no zone affinity). On `Failed`/`Closed` the mappings and manifest are removed; a
zone-targeted request whose zone no longer has (or never had) a mapped server then fails with
`RpcZoneUnavailableException` — it is never quietly executed by a server that does not serve
the zone (validation-2 V2-1). The first-available fallback applies only to zone-agnostic
requests. On a successful reconnect the mappings are reconciled with the fresh handshake:
zones the server no longer claims are pruned, so a server that restarts owning a different
zone does not keep receiving its old zone's traffic.

## What this replaces

The Shooter sample's hand-rolled resilience layer (`ConnectionResilienceManager`, heartbeat
probes, poll watchdogs, reflection-based `IsConnected` sniffing, string-matched disconnect
detection) was the requirements source for this feature; see
`openspec/changes/archive/2026-07-10-add-client-reconnection/proposal.md` for the list of
sample code these framework capabilities make deletable.

## Test coverage

- `test/Rpc/Orleans.Rpc.Tests/ReconnectionTests.cs` — server kill/restart mid-traffic,
  in-flight fail-fast, reconnecting-window fail-fast + retry-policy bypass, attempt
  exhaustion, disabled reconnection, deliberate stop from `Connected`.
- `UdpDropReconnectionTests.cs` — silent UDP blackhole via an in-test proxy, detection within
  `DisconnectTimeoutMs`, recovery when traffic resumes.
- `ReconnectionAdversarialTests.cs` — half-open peer (attempt bounded by
  `ConnectionTimeoutMs`), stop landing mid-reconnect-attempt (no state events after `Closed`),
  cleanup-before-`Failed`-event ordering.
- `ReconnectionPolicyUnitTests.cs` — option validation, backoff formula and overflow
  saturation, stale-zone pruning on handshake refresh (including that an ack's claims about
  *other* servers are ignored), typed exception from a disposed placeholder connection.
- `ZoneRetentionTests.cs` — multi-server zone routing end to end: zone-targeted fail-fast
  during an outage, typed `RpcZoneUnavailableException` after `Failed` (no cross-zone
  fallback), stale-zone pruning when a server restarts into a different zone.
- `ReconnectionLossDuringAttemptTests.cs` — a transport-level loss during a reconnect attempt
  fails that attempt instead of waiting out the handshake budget.
- `FreshChaosProbes.cs` — cleanup-before-`Failed`-event on the reconnection-disabled path; a
  peer that rejects the transport connect surfaces a typed connection failure.
- `ShutdownLatencyProbes.cs` — `StopAsync`/`Dispose` latency while a loop is in backoff or an
  attempt is in flight; `StopAsync` honors an already-cancelled shutdown token.
- `ObserverTests.cs` — live observer-id replay on a replacement transport while the server
  activation and application subscription survive, with callbacks resuming without `Subscribe`.

Known gaps (tracked in ROADMAP 1.3b): no test asserts the initial `Connecting` transition,
contract mismatch on reconnect, that reconnection never engages for initial connects, or
jitter decorrelation under a reconnect storm.
