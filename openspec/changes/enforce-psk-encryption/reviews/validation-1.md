# WP5.1 / enforce-psk-encryption — adversarial security validation, round 1

Fix commits reviewed: `16232b85a..884f06073`.

## Method

Because the Codex-driven `/security-review` shell-out was refused by the harness's own
cybersecurity filter, this authorized defensive audit was run directly against the seven
highest-risk areas for an encrypted UDP transport, reading the implementation source rather
than trusting the change's self-report.

## Verdict

No HIGH or MEDIUM exploitable confidentiality/integrity/authentication defect found. The PSK v2
design is sound across plaintext/downgrade admission, AES-GCM nonce reuse, record + handshake
replay, mutual transcript-bound authentication, constant-time secret comparison, CSPRNG usage /
key derivation, and connection-confusion isolation.

## Findings (all non-blocking)

### H1 — Medium (DoS class) — a single injected in-phase frame aborts an in-progress handshake
`PskEncryptedTransport.cs:363-366`. Unexpected-but-parseable frames during `Handshaking` call
`RejectHandshake` and tear the connection down. Mitigated because handshake frames traverse the
inner transport as `ReliableOrdered`, so injection must beat LiteNetLib sequencing, not raw UDP
spoofing. Recommend drop-and-ignore (as already done for excess encrypted records) instead of
failing the connection. Availability-only; not an integrity/confidentiality break.

### H2 — Low (by design) — `AllowUnencrypted=true` admits unauthenticated plaintext
`DtlsPskOptions.cs:21`, `PskEncryptedTransport.cs:373-392`. Off by default, loud per-connection
warning, documented as insecure/migration-only.

### H3 — Informational — dead configuration surface
`DtlsPskOptions` advertises `CipherSuite`, `MaxRecordSize`, `EnableSessionResumption`,
`SessionCacheSize`, `RetransmissionTimeoutMs`; the v2 transport consults none of them. Recommend
removing or wiring up so operators are not misled about enforced constraints.

## Positive verification detail

- Fail-closed: both `Mode = PassThrough` sites gated on `AllowUnencrypted`; keyless client rejected
  by `ValidateConfiguration` unless explicitly opted in.
- Nonce: per-direction random base XOR monotonic 64-bit sequence; exhaustion throws, no wrap;
  reconnect re-derives keys from a transcript-bound salt.
- Replay: check-then-set under `_receiveLock`; replayed hello gets a fresh server nonce -> different
  transcript.
- Auth: label-separated `server-proof`/`client-proof`/`server-finished` proofs defeat reflection;
  each side verifies the peer proof before admitting application data.
- Constant-time `CryptographicOperations.FixedTimeEquals` for all secret comparisons.
