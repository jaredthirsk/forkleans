# rpc-method-dispatch Specification

## Purpose
TBD - created by archiving change replace-method-dispatch-with-invokables. Update Purpose after archive.
## Requirements
### Requirement: RPC requests SHALL carry the Orleans generated invokable as the method payload

`Protocol.RpcRequest` SHALL identify the target method exclusively by the serialized Orleans
generated invokable (`InvokablePayload`), serialized as a single polymorphic object. The request
SHALL NOT carry an ordinal `MethodId`, a re-serialized argument array, or a `ReturnTypeName`.
`GrainId`, `InterfaceType`, `TimeoutMs`, and `TargetZoneId` SHALL be retained for activation
lookup, routing, and timeout handling.

#### Scenario: Client serializes the invokable it already holds

- **WHEN** a grain method is called through a proxy wired to the RPC runtime and
  `RpcGrainReferenceRuntime.InvokeMethodAsync(reference, invokable, options)` runs
- **THEN** the invokable object itself is serialized into `RpcRequest.InvokablePayload` with an
  isolated serializer session, and the request contains no ordinal method id and no separately
  serialized argument array

#### Scenario: No assembly scanning or hash fallback on the call path

- **WHEN** any RPC method call is dispatched from the client
- **THEN** no loaded-assembly scan is performed to resolve the interface type and no
  hash-of-method-name fallback id can be produced (the code paths do not exist)

### Requirement: The server SHALL dispatch by executing the deserialized invokable against the activation

The server SHALL deserialize `InvokablePayload` to `IInvokable`, resolve or create the target
activation from `GrainId`, bind it via `SetTarget(grainContext)`, and execute
`await invokable.Invoke()`. The server SHALL NOT maintain an ordinal method table and SHALL NOT
dispatch via `MethodInfo.Invoke`.

#### Scenario: Method executes on the correct grain

- **WHEN** the server receives a valid `RpcRequest` for grain G and method M
- **THEN** the generated invokable for M executes against G's activation and the method's result
  is returned to the client

#### Scenario: Overloaded methods dispatch to the correct overload

- **WHEN** a grain interface declares overloads (e.g. `Task<string> Do(int x)` and
  `Task<string> Do(string x)`) and the client calls each overload
- **THEN** each call executes the matching overload on the server, because the invokable's
  concrete type identifies the exact method signature

#### Scenario: Interface evolution cannot misroute calls

- **WHEN** a method is inserted into a grain interface at a position that changes the
  alphabetical ordering of the remaining methods
- **THEN** calls to pre-existing methods still execute those same methods (method identity
  travels as the invokable type, not a positional index), and no call is silently routed to a
  different method

### Requirement: Grain results and exceptions SHALL propagate as serialized Orleans Response objects

The server SHALL serialize the `Response` returned by `invokable.Invoke()` into
`RpcResponse.Payload`. The client SHALL deserialize it, returning the typed result for a
successful response and rethrowing the contained exception for an `ExceptionResponse`.
`RpcResponse.Success`/`ErrorMessage` SHALL be used only for transport-level failures
(authorization denial, payload deserialization failure, activation failure).

#### Scenario: Typed return value round-trips

- **WHEN** a grain method returns a value of a `[GenerateSerializer]` type
- **THEN** the client receives that value with its original type

#### Scenario: Grain exception rethrown with its original type

- **WHEN** a grain method throws `InvalidOperationException("bad state")`
- **THEN** the client call faults with an `InvalidOperationException` whose message is
  "bad state", not a generic wrapper exception carrying only a string

#### Scenario: Void-returning method completes without marker bytes

- **WHEN** a grain method returning plain `Task` completes
- **THEN** the client call completes successfully and no `VoidTaskResult` or custom marker byte
  is serialized

### Requirement: Wire serialization SHALL use one isolated serializer session per message

Every serialization and deserialization of an invokable payload or response payload SHALL use a
fresh `SerializerSession` (no session reuse across messages), preserving value-oriented
serialization between independent client and server runtimes. The custom per-argument `0xFF`
framing format and the `0x00` result marker byte SHALL NOT be used on the request/response
dispatch path. (Known deviation: the dormant `IAsyncEnumerable` streaming path — ordinal
dispatch, no callers — retains the `0x00` marker in its item serialization until it is
reworked or deleted; tracked as ROADMAP item 1.8 per validation-1 finding 6.)

#### Scenario: Repeated string arguments serialize by value

- **WHEN** the same string value appears in arguments of two consecutive RPC calls
- **THEN** the second call's payload deserializes correctly on the server (no dangling
  cross-message reference), because each message used a fresh session

#### Scenario: No custom framing markers on the wire

- **WHEN** any v2 request or response payload is produced
- **THEN** the payload is a single Orleans-serialized object with no leading `0xFF` or `0x00`
  marker byte and no per-argument length-prefixed segments

### Requirement: Server-side authorization SHALL resolve the method from the invokable

When an authorization filter is configured, the server SHALL resolve the target `MethodInfo` and
interface type from the deserialized invokable (`GetMethod()`, `GetInterfaceType()`) before
executing it, and SHALL NOT create a grain activation solely to resolve the method.

#### Scenario: Unauthorized call is rejected before execution

- **WHEN** an authorization filter denies a request
- **THEN** the server responds with a transport-level authorization failure and the grain method
  does not execute

