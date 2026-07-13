## MODIFIED Requirements

### Requirement: Protocol version mismatches SHALL fail the handshake

The RPC protocol version SHALL be 4 for invokable-based client-to-server dispatch, observer
registration, and server-to-client observer invocation with correlated callback responses. The
client SHALL reject a handshake acknowledgment whose protocol version differs from its own with a
descriptive exception; the server SHALL refuse to process requests, observer registrations, or
observer callback responses from connections that have not completed a version-4 handshake. Wire
message-type bytes 6-8 SHALL remain reserved for the retired push-streaming protocol; observer
control/invocation messages SHALL use bytes beginning at 9. A two-way observer request SHALL carry
an explicit response expectation so a v3 peer cannot silently omit its response.

#### Scenario: Version mismatch is a loud failure

- **WHEN** the client receives a handshake acknowledgment with a protocol version other than 4
- **THEN** the connection fails with an exception stating the expected and received versions, and
  no requests, observer registrations, or observer callback responses are sent

#### Scenario: Pre-two-way peer cannot silently accept an awaited observer reference

- **WHEN** a protocol-v4 peer attempts to connect to a protocol-v3 peer which does not implement
  correlated observer responses
- **THEN** the handshake fails before either peer can accept an awaited observer subscription it
  cannot complete
