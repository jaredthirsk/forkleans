# rpc-client-resilience (delta)

## ADDED Requirements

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
