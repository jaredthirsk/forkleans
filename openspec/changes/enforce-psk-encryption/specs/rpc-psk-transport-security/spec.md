## ADDED Requirements

### Requirement: Encrypted-Only PSK Admission

The PSK transport SHALL fail closed by default and SHALL expose a logical RPC connection or
application payload only after that physical connection completes the mutually authenticated PSK
handshake.

#### Scenario: Unauthenticated client sends application traffic
- **WHEN** `AllowUnencrypted` is false
- **AND** a physical client sends non-handshake application traffic before PSK authentication
- **THEN** the transport rejects the traffic
- **AND** it does not raise `DataReceived` or `ConnectionEstablished` for that logical connection

#### Scenario: Downgrade is attempted during a handshake
- **WHEN** a connection has sent any PSK handshake frame
- **AND** it then sends malformed, unexpected, failed-proof, or plaintext traffic
- **THEN** the transport rejects the traffic and fails the handshake
- **AND** it does not convert the connection to plaintext pass-through

#### Scenario: Application sends before authentication
- **WHEN** application code calls either transport send API for a connection which is neither PSK
  authenticated nor explicitly selected for insecure pass-through
- **THEN** the send fails
- **AND** no application payload is emitted in plaintext

### Requirement: Explicit Insecure Plaintext Opt-In

The PSK transport SHALL provide an `AllowUnencrypted` option which defaults to `false`, is controlled
only by local configuration, and is prominently identified as insecure in API documentation,
runtime logs, and the PSK security guide.

#### Scenario: Operator enables mixed plaintext mode
- **WHEN** `AllowUnencrypted` is explicitly true
- **AND** a connection sends non-PSK traffic before beginning a PSK handshake
- **THEN** the transport may select plaintext pass-through for that connection
- **AND** it logs that the connection is unauthenticated and unencrypted

#### Scenario: Peer attempts to enable plaintext remotely
- **WHEN** `AllowUnencrypted` is false
- **AND** a peer sends any plaintext-mode indicator or non-PSK payload
- **THEN** the local policy remains encrypted-only
- **AND** the peer's traffic is rejected

### Requirement: Mutual PSK Handshake Authentication

The PSK handshake SHALL use fresh client and server nonces plus canonical transcript-bound,
role-separated proofs so that each endpoint proves possession of the PSK, and the client SHALL wait
for server confirmation before considering the connection established.

#### Scenario: Both peers possess the same PSK
- **WHEN** the client verifies the server proof
- **AND** the server verifies the client proof
- **AND** the client verifies the server confirmation
- **THEN** both endpoints derive matching directional traffic state
- **AND** each endpoint raises `ConnectionEstablished` exactly once

#### Scenario: Client uses the wrong PSK
- **WHEN** the client cannot verify the server's transcript proof
- **THEN** `ConnectAsync` fails with an authentication error without waiting for the general timeout
- **AND** neither endpoint admits application traffic for that connection

#### Scenario: Handshake frame is replayed
- **WHEN** an attacker replays a hello, challenge, response, or finished frame from an earlier or
  already-completed exchange
- **THEN** fresh transcript nonces or the connection state transition cause verification to fail
- **AND** the replay does not establish or re-establish a session

### Requirement: Connection-Scoped Handshake State

The PSK transport SHALL isolate handshake state, completion, errors, and cleanup by physical
connection so that activity on one connection cannot authenticate or fail another connection.

#### Scenario: Concurrent handshakes complete out of order
- **WHEN** two connections on one transport perform valid handshakes concurrently
- **AND** their frames complete in a different order than they began
- **THEN** each waiter completes only from its own transcript and connection state

#### Scenario: One concurrent connection fails
- **WHEN** one of multiple handshakes closes or fails authentication
- **THEN** only that connection's waiter and session are failed and destroyed
- **AND** other handshakes can continue normally

#### Scenario: Lookup completes after connection teardown
- **WHEN** an asynchronous server PSK lookup outlives a connection close, replacement, or handshake
  timeout
- **THEN** its cancellation or stale generation prevents it from installing session state
- **AND** the closed connection is not resurrected

### Requirement: Replay-Safe AES-GCM Records

The PSK transport SHALL use independent directional traffic keys and nonce bases, a unique
sequence-derived nonce for every record under a key, authenticated record metadata, and a bounded
sliding receive window which never accepts the same authenticated sequence twice.

#### Scenario: Encrypted record is replayed exactly
- **WHEN** an already accepted encrypted record is received again within or outside the reorder
  window
- **THEN** the duplicate is rejected and its plaintext is not delivered again

#### Scenario: Replay sequence is edited
- **WHEN** an attacker changes the sequence metadata on a captured ciphertext
- **THEN** AES-GCM authentication fails because the sequence determines the nonce and is associated
  data
- **AND** the receive window is not advanced

#### Scenario: Authentic records arrive out of order
- **WHEN** distinct authentic records arrive out of order within the replay window
- **THEN** each previously unseen record is accepted exactly once

#### Scenario: Send sequence would overflow
- **WHEN** a sender can no longer construct a never-before-used sequence nonce under the current key
- **THEN** it fails the send and requires a new session instead of reusing a nonce

### Requirement: PSK Material Ownership

The PSK transport SHALL keep private copies of application-supplied PSK material and SHALL erase its
private PSK, nonce, proof, traffic-key, and nonce-base material whenever a session fails, is replaced,
closes, stops, or is disposed.

#### Scenario: Session is disposed
- **WHEN** a PSK session is torn down
- **THEN** the session's private sensitive buffers are zeroed
- **AND** the application-owned PSK buffer remains unchanged for reconnect or rotation handling
