## Context

RPC and Orleans can run in one process, but both use several Orleans service types. The historical
`TryAdd` fallbacks left the selected runtime dependent on which builder ran first. Some RPC
internals also need a runtime-specific service after construction, so forcing those through normal
constructor injection risks reintroducing circular startup dependencies.

## Goals / Non-Goals

- Goals:
  - Make shared Orleans service ownership independent of registration order.
  - Preserve standalone RPC through an explicit opt-in.
  - Keep RPC's lazy `ConsumeServices()`/first-use resolution model intact.
  - Make public consumers independent of the `"rpc"` string.
- Non-Goals:
  - Merge the Orleans and RPC runtimes or make RPC a clustered Orleans transport.
  - Change the service key (`"rpc"`).

## Decisions

- Normal `UseOrleansRpc*`/`AddOrleansRpc*` setup installs only keyed registrations for services
  whose Orleans implementations differ. RPC-only public services such as `IRpcClient` remain
  unkeyed because they have no Orleans equivalent.
- `UseOrleansRpcStandalone` and `UseOrleansRpcClientStandalone` install the old unkeyed aliases
  intentionally. The matching builder and `IServiceCollection` forms are provided for each role.
- `IServiceProvider` extension methods expose the RPC client and keyed RPC services. The service
  key remains an implementation detail of those extensions.
- Standalone registration records the alias descriptors it owns. A startup validator examines the
  final `IServiceCollection` snapshot: an unkeyed conflicting descriptor not owned by standalone
  aliases is an Orleans (or other incompatible) registration and fails before RPC begins serving.
- RPC activations use a small activation-only service-provider wrapper to obtain the keyed RPC
  `IGrainRuntime`, rather than relying on a root unkeyed runtime. This keeps Orleans grain
  activations on their own runtime in a co-hosted process.

## Risks / Trade-offs

- Existing standalone applications which resolve `IClusterClient` or `IGrainFactory` unkeyed must
  opt in explicitly. The startup failure message and migration documentation make this visible.
- The diagnostic uses registration descriptors rather than implementation type names, so it is
  robust to Orleans implementation changes and to registration order.

## Migration Plan

1. Replace pure RPC host setup with the corresponding standalone method when unkeyed Orleans
   interfaces are required for compatibility.
2. In combined Orleans/RPC hosts, retain normal RPC setup and obtain RPC services via typed
   accessors.
3. If standalone mode and Orleans registrations share a container, split the hosts or remove the
   standalone mode; startup will reject the ambiguous configuration.
