# Differences from Orleans

Granville RPC reuses Orleans contracts, serialization, code generation, and grain-reference
shapes, but it is a direct client-to-server RPC runtime rather than an Orleans cluster. It is
intended to coexist with Orleans in one process without allowing either runtime to silently take
over the other's services.

## Runtime model

| Area | Orleans | Granville RPC |
|---|---|---|
| Topology | Clustered silos, gateways, membership | Direct client/server connections over a configured transport |
| Discovery | Cluster membership and gateways | Configured endpoints and RPC server-directory/routing abstractions |
| Manifest | Cluster-wide manifest from silos | RPC-owned manifest for connected RPC servers |
| Activations | Scheduler-backed turn execution | Per-activation serial turns and lifecycle; opted-out RPC calls run genuinely concurrently |
| Transport | Orleans networking stack | Pluggable RPC transport, currently focused on UDP |

See [ACTIVATION-SEMANTICS.md](ACTIVATION-SEMANTICS.md) for the precise activation contract and
its deliberate divergences.

## DI coexistence

Normal `UseOrleansRpc` and `UseOrleansRpcClient` registration is **keyed-only** for Orleans service
types that have different RPC implementations. The key is internally `"rpc"`, but application code
must use the typed accessors below rather than resolving that string itself.

| Service area | Normal RPC registration | Orleans registration in a co-hosted container |
|---|---|---|
| `IGrainFactory` and reference runtime | Keyed RPC service | Unkeyed Orleans service |
| `IClusterManifestProvider` and resolvers | Keyed RPC service | Unkeyed Orleans service |
| Client `IClusterClient` and lifecycle | No RPC unkeyed alias | Unkeyed Orleans service |
| Server `IGrainRuntime`, manifest map, local silo details | Keyed RPC service | Unkeyed Orleans service |
| `IRpcClient` | Unkeyed (RPC-specific, no Orleans equivalent) | Not applicable |

This makes these two registrations equivalent:

```csharp
// Either registration order is supported.
services.AddOrleansClient(/* ... */);
services.AddOrleansRpc(/* ... */);

// Or:
services.AddOrleansRpc(/* ... */);
services.AddOrleansClient(/* ... */);
```

In both cases, unkeyed Orleans requests resolve to Orleans and the typed RPC accessors resolve to
RPC. Do not rely on last-registration-wins behavior.

### Typed RPC access

The following accessors keep the service key out of consumer code:

```csharp
using Granville.Rpc;
using Granville.Rpc.Hosting;

// RPC-only client service: safe to inject directly or obtain explicitly.
IRpcClient rpcClient = serviceProvider.GetRequiredRpcClient();

// RPC-owned Orleans abstractions in a co-hosted process.
IGrainFactory rpcFactory = serviceProvider.GetRequiredRpcGrainFactory();
IClusterManifestProvider rpcManifest =
    serviceProvider.GetRequiredRpcService<IClusterManifestProvider>();
```

`GetRequiredRpcService<T>()` is available for other RPC-owned keyed services. It is also what the
RPC runtime uses after construction where lazy resolution is necessary to avoid circular dependency
graphs; it does not change the `OutsideRpcClient.ConsumeServices()` first-use pattern.

### Explicit standalone mode

An RPC-only application that needs Orleans-compatible unkeyed aliases must say so explicitly:

```csharp
using var server = Host.CreateDefaultBuilder()
    .UseOrleansRpcStandalone(rpc =>
    {
        rpc.ConfigureEndpoint(4000);
        rpc.UseLiteNetLib();
    })
    .Build();

using var client = Host.CreateDefaultBuilder()
    .UseOrleansRpcClientStandalone(rpc =>
    {
        rpc.ConnectTo("127.0.0.1", 4000);
        rpc.UseLiteNetLib();
    })
    .Build();
```

The equivalent `AddOrleansRpcStandalone`, `AddOrleansRpcClientStandalone`, and builder extension
methods are available for applications that compose `IServiceCollection` directly. Standalone mode
adds unkeyed aliases such as `IGrainFactory` and `IClusterClient` for migration compatibility.

Do **not** combine standalone mode with Orleans in one service container. Startup validates the
final registrations and fails fast with an actionable error if it sees a conflicting unkeyed
service. Use normal keyed RPC registration plus the typed accessors instead, or put standalone RPC
in a separate host/container.

## Co-hosted application pattern

The Shooter ActionServer is the reference shape: it hosts an Orleans client and an RPC server in
one process. Orleans consumers continue to inject or resolve unkeyed `IClusterClient`; RPC server
internals use keyed services, and temporary RPC clients are separate explicit-standalone hosts.

```csharp
// Existing Orleans client behavior remains unkeyed.
var orleansClient = serviceProvider.GetRequiredService<IClusterClient>();

// If this host also contains an RPC client, select it explicitly.
var rpcClient = serviceProvider.GetRequiredRpcClient();
```

RPC activation construction similarly receives an activation-local service provider that selects
the keyed RPC `IGrainRuntime` and `IGrainFactory`. That prevents an RPC grain from accidentally
capturing Orleans' unkeyed runtime while preserving Orleans' own runtime for Orleans activations.

## Other intentional scope differences

RPC does not provide Orleans clustering, membership, persistence, reminders, transactions, or
server-to-server messaging. Streaming is supported over RPC through Orleans' pull-based async
enumeration model; observer callbacks remain a separate planned feature. Use the RPC APIs only for
the direct client/server traffic they model, and retain Orleans APIs for clustered actor behavior.
