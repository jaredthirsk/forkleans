## MODIFIED Requirements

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
