## Context

The current decorator recognizes handshake traffic from a single leading byte. Before a session is
established, every other inbound branch can become permanent pass-through and both public send APIs
fall back to plaintext. The client authenticates to the server with
`HMAC-SHA256(serverNonce, PSK)`, but the server never proves possession of the PSK and the client
reports success immediately after sending its response.

The encrypted record contains both a sequence number and a transmitted nonce, but neither header is
supplied as AES-GCM associated data and their relationship is not checked. Editing only the
unauthenticated sequence permits captured ciphertext to pass the replay pre-check. Exact duplicate
sequences inside the nominal out-of-order window are also accepted because no received-sequence
bitmap exists.

This change assumes an active network attacker who can observe, inject, remove, reorder, and replay
packets. It does not claim forward secrecy: compromise of a PSK can expose sessions recorded under
that PSK. It also does not replace the separate resource-exhaustion work in `add-ddos-protection`.

The record design follows the established constraints that GCM nonces must be unique for a given
key and that sequence-based protocols need an authenticated sliding replay window. Relevant primary
references are [NIST SP 800-38D](https://csrc.nist.gov/pubs/sp/800/38/d/final),
[RFC 8446 section 4.4](https://www.rfc-editor.org/rfc/rfc8446.html#section-4.4), and
[RFC 6479](https://www.rfc-editor.org/rfc/rfc6479.html).

## Goals / Non-Goals

- Goals:
  - Make PSK configuration encrypted-only and fail-closed by default in both directions.
  - Prove PSK possession by both peers before exposing a logical RPC connection.
  - Isolate handshake state and completion by physical connection.
  - Guarantee AES-GCM nonce uniqueness for a session and reject every encrypted-record replay.
  - Preserve bounded out-of-order encrypted delivery needed by unreliable RPC delivery modes.
  - Provide an intentionally loud migration escape hatch for plaintext peers.
- Non-Goals:
  - Implement DTLS/TLS wire compatibility, certificates, PAKE, forward secrecy, or PSK rotation.
  - Add 0-RTT or session resumption.
  - Add per-peer disconnect support to `IRpcTransport`; rejected traffic is not admitted above the
    decorator, while physical-peer eviction remains transport/DDoS work.
  - Change RPC authorization policy or keyed DI registration.

## Decisions

### Decision 1: Use a versioned, transcript-bound four-flight handshake

Handshake frames receive an unambiguous fixed magic value, protocol version, message type, and
canonical length encoding. The exchange is:

1. `ClientHello(identity, clientNonce)`
2. `ServerChallenge(serverNonce, serverProof)`
3. `ClientResponse(clientProof)`
4. `ServerFinished(serverConfirmation)`

The transcript includes the exact canonical frame fields, including identity, protocol version,
both fresh random nonces, and prior proofs. HKDF-SHA256 derives separate client-proof,
server-proof/server-confirmation, client-to-server traffic, server-to-client traffic, and nonce-base
material using protocol- and role-specific labels. Each proof is HMAC-SHA256 over the applicable
transcript hash and is compared with `CryptographicOperations.FixedTimeEquals`.

The client verifies `serverProof` before sending its own proof. The server verifies `clientProof`
before establishing its session and emitting `ServerFinished`. The client does not establish the
session, raise `ConnectionEstablished`, complete `ConnectAsync`, or send application data until it
verifies `ServerFinished`. This supplies server authentication and explicit confirmation that the
server accepted the client.

Alternatives considered:

- Add only an HMAC to the old challenge: this authenticates the server but retains ambiguous
  framing, no fresh client contribution, and the early client-success race.
- Adopt a third-party DTLS stack now: stronger protocol reuse, but a materially larger dependency
  and integration change than WP5.1. The custom protocol remains deliberately small and documented
  rather than being described as DTLS.

### Decision 2: Make handshake state connection-scoped and transition-only

Each connection/session owns its handshake state and completion source. Server-side keys prefer the
inner transport's non-empty connection ID; client-side keys use the remote endpoint because the
current client transport omits a connection ID on data events. Endpoint-to-session mappings are
value-checked during cleanup so a stale close cannot remove a replacement session.

Only the expected next frame is accepted in each state. Duplicate, stale, cross-connection, or
out-of-order handshake frames fail that handshake; they can never select plaintext mode. A close or
handshake error completes only that connection's waiter exceptionally and destroys its key
material. Each pending state has a lifetime cancellation source and handshake deadline; PSK lookups
receive that token and must re-check the connection generation before installing results, so a late
lookup cannot resurrect a closed, replaced, or timed-out connection. This removes the single
`_clientHandshakeCompletion` cross-talk risk.

### Decision 3: Fail closed outside private handshake sends

Public `SendAsync` and `SendToConnectionAsync` encrypt established sessions, explicitly forward a
connection already selected for insecure pass-through, or throw. Only private handshake helpers
may send unauthenticated handshake frames through the inner transport.

With `AllowUnencrypted == false` (the default), non-handshake traffic, malformed frames, unsupported
versions, encrypted records before authentication, and plaintext after authentication are dropped
and never raise `DataReceived` or `ConnectionEstablished`. Recognizable handshake failures receive a
small generic error where safe; arbitrary input is not reflected to avoid amplification.

`ConnectAsync` validates that a secure client has both identity and key before connecting and
surfaces authentication rejection, invalid server proof, or server error as an
`AuthenticationException` instead of waiting for the general timeout.

### Decision 4: Keep mixed mode explicit, local, and sticky per connection

`DtlsPskOptions.AllowUnencrypted` defaults to `false`. When it is `true`, a connection whose first
application frame is not a PSK protocol frame may be selected for plaintext pass-through. Once any
PSK handshake frame is observed, that connection is permanently on the secure path and any
handshake failure is terminal; malformed or failed PSK traffic cannot fall back to plaintext.

The option is controlled only by local configuration and is never negotiated from the peer. Startup
and connection selection log warnings containing `INSECURE`, and XML/API documentation plus the PSK
guide state that the endpoint accepts unauthenticated, observable, and modifiable traffic. Existing
PSK-v1 peers are not silently downgraded; secure peers must upgrade together. Mixed mode makes no
active-downgrade-resistance claim: operators should isolate it to a separately restricted migration
endpoint.

### Decision 5: Derive deterministic nonces and authenticate the record header

Directional traffic keys and 96-bit nonce bases are derived independently. For each direction, the
sender starts at sequence 1, rejects counter exhaustion, and constructs the AES-GCM nonce by XORing
the padded 64-bit sequence into that direction's nonce base. The wire record carries a versioned
type and sequence but no attacker-chosen nonce. The complete record header is AES-GCM associated
data, so changing the sequence or protocol metadata invalidates the tag.

The receiver verifies records under a per-session lock and maintains a bitmap-backed sliding replay
window. A sequence already represented by a set bit or older than the window is rejected. A new
sequence advances the bitmap only after AES-GCM authentication succeeds, preventing forged high
sequences from moving the window. This preserves bounded packet reordering without accepting exact
duplicates.

### Decision 6: Own and erase key material

`PskSession` copies PSK bytes supplied by options/lookups instead of zeroing application-owned
arrays when a session is disposed. It clears its private PSK copy, nonces, proof material, traffic
keys, and nonce bases on failure, replacement, close, stop, and disposal. Replaced sessions are
disposed immediately.

## Risks / Trade-offs

- The wire protocol is intentionally incompatible with the current insecure handshake. Both secure
  endpoints must deploy together; mixed plaintext mode is not protocol-version compatibility.
- A custom PSK handshake is easier to audit than the present ad-hoc exchange but does not inherit a
  formal TLS security proof. The design minimizes primitives to HKDF, HMAC, random nonces, and
  AES-GCM, uses transcript binding and role separation, and will receive the planned adversarial
  validation stage.
- A bounded replay window drops authentic packets reordered beyond the window. The window will be
  sized and tested for the transport's unreliable modes; ordered modes are unaffected.
- The decorator cannot forcibly remove one server-side physical peer through today's
  `IRpcTransport` abstraction. It still rejects the logical connection by suppressing admission and
  all traffic. Physical resource controls remain in the DDoS work package.
- PSKs with low entropy remain vulnerable to offline guessing from captured proof transcripts.
  Documentation will require cryptographically random keys of at least 128 bits.
- The clear handshake necessarily exposes the claimed PSK identity, and possession of a shared PSK
  authenticates membership in that PSK relationship rather than a globally unique server identity.
  Both limitations will be stated explicitly.

## Migration Plan

1. Upgrade server and client packages together.
2. Leave `AllowUnencrypted` unset for encrypted-only endpoints (the new default).
3. If a staged migration truly requires plaintext clients, set `AllowUnencrypted = true` only on a
   separately restricted endpoint and treat every plaintext caller as unauthenticated.
4. Remove the option as soon as all peers use the new handshake.
5. Roll back by deploying both old endpoints together; do not use mixed mode as a secure-protocol
   rollback mechanism.

## Open Questions

- None for implementation. The adversarial validation stage may recommend replacing the custom
  handshake with a maintained DTLS implementation as a future change.
