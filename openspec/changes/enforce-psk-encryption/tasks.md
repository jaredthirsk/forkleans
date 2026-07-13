## 1. Baseline and test harness

- [x] 1.1 Record the existing security test baseline.
- [x] 1.2 Add an in-memory/capturing `IRpcTransport` test harness which preserves connection IDs,
  endpoints, delivery order, and captured frames without exposing pooled-memory races.

## 2. Secure configuration and admission policy

- [x] 2.1 Add `DtlsPskOptions.AllowUnencrypted` with a secure `false` default and explicit insecure
  API documentation.
- [x] 2.2 Validate server/client PSK configuration and make both public send paths fail closed before
  authentication.
- [x] 2.3 Restrict plaintext pass-through to locally enabled, pre-handshake mixed-mode connections;
  ensure failed or malformed PSK traffic can never downgrade.

## 3. Mutually authenticated handshake

- [x] 3.1 Implement versioned/magic-delimited canonical handshake frames with fresh client and
  server nonces.
- [x] 3.2 Implement transcript-bound, role-separated server proof, client proof, server confirmation,
  and directional HKDF key derivation.
- [x] 3.3 Replace `_clientHandshakeCompletion` with connection-scoped transition state and failure/
  close cleanup; cancel and generation-check asynchronous lookups and expire pending handshakes.
- [x] 3.4 Surface wrong-key, unknown-identity, invalid-proof, and remote handshake errors cleanly
  without exposing sensitive details.

## 4. AES-GCM record and replay hardening

- [x] 4.1 Derive per-direction nonce bases, construct deterministic sequence nonces, authenticate the
  record header, and fail before sequence exhaustion.
- [x] 4.2 Replace the permissive last-sequence check with an authenticated sliding replay bitmap that
  rejects duplicates and retains bounded out-of-order delivery.
- [x] 4.3 Copy application-owned PSKs into session state and zero all private key material on every
  teardown/replacement path.

## 5. Security regression tests

- [x] 5.1 Test that a plaintext/unauthenticated client is not admitted by default and no payload is
  delivered.
- [x] 5.2 Test downgrade attempts using malformed, unexpected, and post-failure handshake/plaintext
  sequences; test the explicit insecure mixed-mode behavior separately.
- [x] 5.3 Test mutual authentication success and clean wrong-PSK/server-proof failure.
- [x] 5.4 Test replayed handshake frames, cross-connection handshake confusion, and independent
  concurrent handshakes.
- [x] 5.5 Test exact encrypted-record replay, sequence-header mutation, bounded reordering, tampering,
  and directional nonce uniqueness.

## 6. Documentation and verification

- [x] 6.1 Update the security index and PSK guide for encrypted-only default behavior, mutual proof,
  protocol incompatibility, clear identity metadata, shared-key authentication limits, key
  requirements, and the `AllowUnencrypted` warning/migration path.
- [x] 6.2 Build the security project and run its complete test suite plus the relevant RPC integration
  tests.
- [ ] 6.3 Run `openspec validate enforce-psk-encryption --strict`, mark every completed task, and append
  the requested WP5.1 status line to `granville/docs/AI-PROMPTS-2026-07.md`.
