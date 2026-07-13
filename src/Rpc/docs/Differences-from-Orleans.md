# Differences from Orleans

Granville RPC reuses Orleans contracts, generated invokables, serialization, and grain-reference
shapes. It is nevertheless a separate direct client/server runtime, not an Orleans cluster. This
page is the compatibility contract for the public alpha: a feature described as “Orleans-shaped”
shares an API or wire representation, not necessarily the complete Orleans runtime semantics.

## Runtime model

| Area | Orleans | Granville RPC |
|---|---|---|
| Topology | Clustered silos, gateways, and membership | Direct client/server connections to configured endpoints |
| Discovery | Cluster membership and gateways | Configured endpoints plus RPC server-directory/routing metadata |
| Dispatch | Orleans-generated invokables | The same generated invokables serialized over the RPC connection |
| Manifest | Cluster-wide manifest | RPC-owned manifest for connected RPC servers |
| Activation execution | Scheduler-backed turns with Orleans interleaving rules | Serial turns per activation; `[Reentrant]` and `[AlwaysInterleave]` calls run genuinely concurrently |
| Transport | Orleans networking stack | Pluggable RPC transport; LiteNetLib is supported, Ruffles currently fails fast |
| Failure recovery | Orleans cluster membership and gateway behavior | Per-server reconnect state machine; in-flight calls fail rather than being replayed |

The RPC protocol does not compute a method ordinal or reflectively invoke a method by name. A
generated invokable carries its method identity and typed arguments. The server deserializes it,
sets its target activation, and invokes it. This is Orleans-compatible generated dispatch, but the
connection, activation catalog, and failure boundary remain RPC-owned.

## DI coexistence

Normal `UseOrleansRpc` and `UseOrleansRpcClient` registration keeps Orleans-shaped RPC services
behind the keyed service key `"rpc"`. Application code should use typed accessors rather than
resolving that string directly:

```csharp
using Granville.Rpc.Hosting;

var rpcFactory = serviceProvider.GetRequiredRpcGrainFactory();
var rpcClient = serviceProvider.GetRequiredRpcClient();
var rpcManifest = serviceProvider.GetRequiredRpcService<IClusterManifestProvider>();
```

An RPC-only application may explicitly opt into unkeyed compatibility aliases with
`UseOrleansRpcStandalone` or `UseOrleansRpcClientStandalone`. Do not use standalone mode in a
container which also configures Orleans. Startup validation is intended to expose conflicting
unkeyed registrations rather than making registration order decide which runtime wins.

## Supported Orleans-shaped capabilities

- Generated grain interfaces and proxies, including typed arguments and results.
- `RpcMethodAttribute` delivery selection: `Unreliable`, `Reliable`, or `ReliableOrdered`.
- Per-activation serial turns, activation/deactivation hooks, idle eviction, and
  `DeactivateOnIdle`.
- Pull-based `IAsyncEnumerable<T>` over unary RPC calls, with batching, cancellation/disposal,
  heartbeat, and orphan-expiry handling.
- Client-local `IGrainObserver` references and server-to-client callbacks over the same connection.
- Reconnection events and automatic same-endpoint reconnection. Applications must decide how to
  re-register application state after a lost server or activation state.

These behaviors are covered in the focused guides for [activation](ACTIVATION-SEMANTICS.md),
[streaming](ASYNC-ENUMERABLE-STREAMING.md), [observers](OBSERVERS.md), and
[connection resilience](CONNECTION-RESILIENCE.md).

## Deliberate limitations

Granville RPC does not implement Orleans clustering, membership, placement, persistence, reminders,
transactions, Orleans streams, grain timers, migration, or server-to-server Orleans messaging.
`GrainCancellationToken` is unsupported; use `CancellationToken` where the RPC contract supports it.
The server-side RPC grain factory cannot create client object references. RPC currently requires
.NET 10 and the Orleans 10.2.1 dependency line, and only LiteNetLib is an operational transport.

RPC is not HTTP. A web sample can use HTTP/HTTPS for its browser UI, discovery, health, or
authentication, but grain calls described here use the configured UDP transport. UDP security and
application authorization must be configured deliberately; the alpha defaults are not a production
security policy.

## Co-hosting guidance

Use stock Orleans APIs for clustered actor behavior and RPC APIs for direct real-time traffic. Keep
the two factories explicit in code, and treat the RPC activation model as its own contract. In
particular, code marked `[Reentrant]` or `[AlwaysInterleave]` must be safe for concurrent execution
even when the corresponding Orleans code would rely on single-threaded interleaving.

Granville RPC is MIT-licensed and not affiliated with or endorsed by Microsoft.
