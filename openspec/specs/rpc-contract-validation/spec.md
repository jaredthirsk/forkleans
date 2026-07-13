# rpc-contract-validation Specification

## Purpose
TBD - created by archiving change replace-method-dispatch-with-invokables. Update Purpose after archive.
## Requirements
### Requirement: The server SHALL publish per-interface contract hashes in the handshake manifest

`RpcGrainManifest` SHALL include a mapping of grain interface type id to a deterministic contract
hash. The hash SHALL be computed from the interface's full public instance method surface —
declared and inherited (canonical form: return type, method name, generic arity, parameter types;
ordinally sorted; SHA-256) — plus the serialized member layout (`[Id]` number → member type) of
every `[GenerateSerializer]` type and every enum reachable from those signatures, transitively
through generic arguments, arrays, and DTO members. It is identical across processes for identical
contracts and changes whenever a method is added, removed, renamed, or its signature altered —
anywhere in the interface's inheritance chain — or when a referenced data type's serialized layout
changes. The server SHALL fail the handshake rather than publish a manifest missing a hash for any
registered interface.

#### Scenario: Identical assemblies produce identical hashes

- **WHEN** client and server load the same grain-interface assembly
- **THEN** both compute the same contract hash for each shared interface

#### Scenario: Method insertion changes the hash

- **WHEN** a new method is added to a grain interface and the server is rebuilt
- **THEN** the server's published hash for that interface differs from the hash computed from the
  old interface definition

#### Scenario: Base-interface change changes the derived hash

- **WHEN** a method inherited from a base grain interface changes signature, even if the base
  interface is not itself registered for validation
- **THEN** the derived interface's contract hash changes

#### Scenario: DTO layout change changes the hash

- **WHEN** a `[GenerateSerializer]` type used in a method signature changes its `[Id]` field
  layout (member added, removed, retyped, or id reassigned) without any method signature changing
- **THEN** the interface's contract hash changes

### Requirement: The client SHALL fail the connection loudly on contract mismatch

During handshake processing, the client SHALL compute local contract hashes for every manifest
interface it can resolve to a locally loaded CLR type and compare them with the server's published
hashes. On any mismatch the client SHALL fail the connection with an `RpcContractMismatchException`
naming each mismatched interface and both hash values. Interfaces known to only one side SHALL NOT
cause failure. Validation SHALL fail closed: if the client cannot enumerate its local grain
interfaces or resolve an interface's type id, the handshake SHALL fail with a descriptive
exception rather than silently validating against a partial or empty interface map.

#### Scenario: Mismatched interface contract rejects the connection

- **WHEN** the server's hash for `IHelloGrain` differs from the client's locally computed hash
- **THEN** the handshake fails with an `RpcContractMismatchException` that names `IHelloGrain`
  and both hashes, and no RPC requests are sent on that connection

#### Scenario: Matching contracts connect normally

- **WHEN** all shared interfaces have equal hashes
- **THEN** the handshake completes and calls proceed

#### Scenario: Server-only interfaces are ignored

- **WHEN** the server manifest lists an interface the client has not loaded
- **THEN** that interface is skipped by validation and the connection succeeds

#### Scenario: Local enumeration failure fails the handshake

- **WHEN** the client cannot enumerate its registered grain interfaces or resolve one of their
  type ids at handshake time
- **THEN** the connection fails with a descriptive exception instead of silently skipping
  contract validation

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
  no requests or observer registrations are sent

#### Scenario: Pre-two-way peer cannot silently accept an awaited observer reference

- **WHEN** a protocol-v4 peer attempts to connect to a protocol-v3 peer which does not implement
  correlated observer responses
- **THEN** the handshake fails before either peer can accept an observer subscription it cannot
  complete
