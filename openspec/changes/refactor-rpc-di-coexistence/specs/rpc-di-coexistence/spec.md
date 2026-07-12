## ADDED Requirements

### Requirement: Order-independent shared service registration

Normal RPC registration SHALL install RPC-owned implementations of Orleans service types using
the `"rpc"` service key and SHALL NOT install unkeyed aliases for those conflicting service types.
The resulting keyed RPC services and unkeyed Orleans services SHALL be independent of registration
order.

#### Scenario: Orleans registers before RPC

- **WHEN** an Orleans implementation is registered before normal RPC setup
- **THEN** the unkeyed Orleans service remains selected and the keyed RPC service resolves to the
  RPC implementation.

#### Scenario: RPC registers before Orleans

- **WHEN** normal RPC setup is registered before an Orleans implementation
- **THEN** the unkeyed Orleans service remains selected and the keyed RPC service resolves to the
  RPC implementation.

### Requirement: Explicit standalone aliases

The system SHALL provide explicit standalone client and server registration APIs that install the
unkeyed RPC aliases needed by a container without Orleans.

#### Scenario: Standalone RPC client

- **WHEN** an application uses explicit RPC client standalone setup
- **THEN** its unkeyed RPC compatibility aliases and its keyed RPC services resolve to the same
  RPC runtime.

### Requirement: Typed RPC service access

The system SHALL provide typed accessors for the RPC client and keyed RPC services so application
code does not need to resolve services using the literal `"rpc"` key.

#### Scenario: Access keyed grain factory

- **WHEN** a consumer requests the RPC grain factory through the typed accessor
- **THEN** the accessor resolves the factory registered with the RPC service key.

### Requirement: Ambiguous standalone diagnostic

The system SHALL fail startup with an actionable configuration error when explicit standalone RPC
aliases coexist with conflicting unkeyed Orleans registrations.

#### Scenario: Standalone aliases mixed with Orleans

- **WHEN** a container has explicit standalone RPC aliases and an unkeyed conflicting Orleans
  service registration
- **THEN** RPC startup fails and directs the user to normal keyed RPC setup or a separate
  standalone container.
