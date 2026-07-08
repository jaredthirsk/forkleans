# rpc-contract-validation

## ADDED Requirements

### Requirement: The server SHALL publish per-interface contract hashes in the handshake manifest

`RpcGrainManifest` SHALL include a mapping of grain interface type id to a deterministic contract
hash. The hash SHALL be computed from the interface's declared public instance method signatures
(canonical form: return type, method name, generic arity, parameter types; ordinally sorted;
SHA-256), so that it is identical across processes for identical contracts and changes whenever a
method is added, removed, renamed, or its signature altered.

#### Scenario: Identical assemblies produce identical hashes

- **WHEN** client and server load the same grain-interface assembly
- **THEN** both compute the same contract hash for each shared interface

#### Scenario: Method insertion changes the hash

- **WHEN** a new method is added to a grain interface and the server is rebuilt
- **THEN** the server's published hash for that interface differs from the hash computed from the
  old interface definition

### Requirement: The client SHALL fail the connection loudly on contract mismatch

During handshake processing, the client SHALL compute local contract hashes for every manifest
interface it can resolve to a locally loaded CLR type and compare them with the server's published
hashes. On any mismatch the client SHALL fail the connection with an `RpcContractMismatchException`
naming each mismatched interface and both hash values. Interfaces known to only one side SHALL NOT
cause failure.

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

### Requirement: Protocol version mismatches SHALL fail the handshake

The RPC protocol version SHALL be 2 for invokable-based dispatch. The client SHALL reject a
handshake acknowledgment whose protocol version differs from its own with a descriptive
exception; the server SHALL refuse to process requests from connections that have not completed
a version-2 handshake.

#### Scenario: Version mismatch is a loud failure

- **WHEN** the client receives a handshake acknowledgment with a protocol version other than 2
- **THEN** the connection fails with an exception stating the expected and received versions,
  and no requests are sent
