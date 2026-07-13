## MODIFIED Requirements

### Requirement: Protocol version mismatches SHALL fail the handshake

The RPC protocol version SHALL be 3 for invokable-based client-to-server dispatch plus observer
registration and server-to-client invocation. The client SHALL reject a handshake acknowledgment
whose protocol version differs from its own with a descriptive exception; the server SHALL refuse
to process requests or observer registrations from connections that have not completed a version-3
handshake. Wire message-type bytes 6-8 SHALL remain reserved for the retired push-streaming protocol;
observer control/invocation messages SHALL use newly assigned bytes beginning at 9.

#### Scenario: Version mismatch is a loud failure

- **WHEN** the client receives a handshake acknowledgment with a protocol version other than 3
- **THEN** the connection fails with an exception stating the expected and received versions, and
  no requests or observer registrations are sent

#### Scenario: Pre-observer peer cannot silently accept an observer reference

- **WHEN** a protocol-v3 peer attempts to connect to a protocol-v2 peer which does not implement
  observer registration or server-to-client invocation
- **THEN** the handshake fails before either peer can accept an observer subscription it cannot
  deliver
