# Change: Enforce PSK encryption

## Why

`PskEncryptedTransport` currently turns unexpected, malformed, or unauthenticated traffic into
plaintext pass-through traffic and also sends application payloads in plaintext whenever no
session is established. An active attacker can therefore bypass the configured PSK policy. The
one-sided handshake and current AES-GCM sequence handling also leave server impersonation and
replay paths open.

## What Changes

- **BREAKING**: `UsePskEncryption()` becomes encrypted-only and fail-closed by default. Neither
  inbound nor outbound application traffic is admitted before a mutually authenticated handshake.
- Add an explicit `DtlsPskOptions.AllowUnencrypted` migration option, defaulting to `false`, with
  prominent API, runtime-log, and guide warnings that it permits unauthenticated plaintext peers.
- Replace the one-sided challenge-response exchange with a versioned, transcript-bound protocol
  containing fresh client and server nonces, role-separated client/server proofs, and server
  confirmation before the client reports success.
- Replace the transport-wide client handshake completion field with connection-scoped handshake
  state so concurrent connections, failures, closes, and reconnects cannot complete one another.
- Bind each AES-GCM record's authenticated sequence to a deterministic per-session nonce and add a
  real sliding replay window which rejects duplicates while retaining bounded out-of-order delivery.
- Add focused transport attack tests for plaintext admission, downgrade attempts, wrong PSKs,
  replayed handshakes and encrypted records, and connection-state isolation.
- Update the PSK security documentation and examples to describe the secure default, the breaking
  wire-protocol change, and the risks of mixed plaintext mode.

## Impact

- Affected specs: new `rpc-psk-transport-security` capability; the existing `rpc-authorization`
  identity flow continues to consume only successfully authenticated PSK sessions.
- Affected code: `src/Rpc/Orleans.Rpc.Security/Transport/`,
  `src/Rpc/Orleans.Rpc.Security/Configuration/DtlsPskOptions.cs`, security tests, and PSK docs.
- Compatibility: both PSK endpoints must upgrade together. Operators which intentionally share an
  endpoint with plaintext clients must set `AllowUnencrypted = true`; this is explicitly insecure.
- Upstream Orleans files are not affected. Keyed RPC DI registration (`"rpc"`) is unchanged.
