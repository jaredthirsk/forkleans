# Tasks — add-client-reconnection

## 1. Abstractions (public surface)

- [x] 1.1 Add `RpcConnectionState` enum (`Connecting`, `Connected`, `Reconnecting`, `Failed`, `Closed`)
- [x] 1.2 Add `RpcConnectionStateChangedEventArgs` (serverId, endpoint, previous/new state,
      attempt number, exception, `IsReconnection`)
- [x] 1.3 Add `RpcConnectionLostException` (serverId, endpoint)
- [x] 1.4 Add `RpcReconnectionOptions` and `RpcClientOptions.Reconnection` property
      (Enabled=true, InitialDelayMs=500, BackoffMultiplier=2.0, MaxDelayMs=30000,
      JitterFactor=0.2, MaxAttempts=10 with -1 = unlimited)

## 2. Client runtime

- [x] 2.1 Per-server connection-state tracker in `OutsideRpcClient` (single reconnect loop per
      server, state transitions, event raising with handler-exception isolation)
- [x] 2.2 Associate pending requests with serverId at send time; on connection loss, complete
      that server's pending requests with `RpcConnectionLostException`
- [x] 2.3 Fail fast in `SendRequestAttemptAsync` / `SendRequestAsync(RpcMessage)` when the
      resolved connection's state is not `Connected`
- [x] 2.4 Reconnect engine: backoff+jitter loop invoking the full connect sequence (new
      transport, handshake, validation, manifest); `Connected(IsReconnection=true)` raised only
      after handshake+manifest complete; `Failed` + cleanup on exhaustion
- [x] 2.5 Rework `OnConnectionClosed`: retain connection-manager entry, zone mappings, and
      manifest while `Reconnecting`; dispose dead transport; full cleanup on `Failed`/`Closed`
      or when reconnection is disabled
- [x] 2.6 Deliberate-shutdown path (`StopAsync`/`Dispose`): cancel reconnect loops, transition
      to `Closed`, suppress reconnection
- [x] 2.7 Async-enumerable manager: record streamId→serverId at routing time; fault that
      server's active operations with `RpcConnectionLostException` on loss
- [x] 2.8 Expose `ConnectionStateChanged` event and per-server state accessor on `IRpcClient`,
      forwarded through `RpcClusterClient`

## 3. Transport

- [x] 3.1 Add `LiteNetLibOptions.DisconnectTimeoutMs` (default 5000) wired to
      `NetManager.DisconnectTimeout` in both client and server LiteNetLib transports

## 4. Tests (`test/Rpc/Orleans.Rpc.Tests`)

- [x] 4.1 `ReconnectionTests`: kill server mid-traffic → `Reconnecting`; restart server →
      `Connected(IsReconnection=true)` and calls succeed
- [x] 4.2 In-flight request fails with `RpcConnectionLostException` promptly on server kill
      (before request timeout); request during `Reconnecting` fails fast; not retried when
      `MaxRetryAttempts > 0`
- [x] 4.3 Attempts exhausted → `Failed`, cleanup verified; `Enabled=false` → immediate `Failed`
- [x] 4.4 Deliberate `StopAsync` → `Closed`, no reconnect attempts
- [x] 4.5 `UdpDropReconnectionTests`: in-test UDP proxy; blackhole traffic → `Reconnecting`
      within `DisconnectTimeoutMs` window; restore traffic → `Connected(IsReconnection=true)`
- [x] 4.6 Re-registration hook: grain call issued from the `Connected(IsReconnection=true)`
      handler succeeds

## 5. Documentation

- [x] 5.1 Update `src/Rpc/docs/` (or `Differences-from-Orleans.md`) with the connection-state
      model, fail-fast semantics, and re-registration guidance
- [x] 5.2 Update `granville/ROADMAP.md` item 1.3 status
