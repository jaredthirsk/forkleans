# Granville RPC limitations

This is the current alpha limitation list. It describes the RPC runtime, not the full Orleans
feature set. For the semantic comparison and supported behavior, see
[Differences from Orleans](Differences-from-Orleans.md).

## Runtime and platform

- RPC is direct client/server communication over a configured UDP endpoint; it is not an Orleans
  cluster and has no membership, placement, persistence, reminders, transactions, Orleans streams,
  migration, grain timers, or Orleans server-to-server messaging.
- The current public package line targets .NET 10 and the stock Orleans 10.2.1 dependency line.
- LiteNetLib is the supported transport. The Ruffles package remains in the graph for compatibility,
  but `UseRuffles()` intentionally throws `NotSupportedException` until its fragmented ordered
  channel problem is resolved.
- No current benchmark in this repository is a performance guarantee. The old July 2025 benchmark
  and hot-path material is historical and should not be used for capacity planning.

## Semantics and recovery

- Each activation serializes ordinary RPC turns and runs activation lifecycle hooks. Calls on a
  `[Reentrant]` grain or methods marked `[AlwaysInterleave]` run genuinely concurrently, unlike
  Orleans' single-threaded interleaving; those grain implementations must be thread-safe.
- Reconnection is same-endpoint recovery. In-flight requests fail with a typed connection-loss
  error and are not replayed. If the server or activation state was lost, application code must
  re-register its state after reconnection.
- Async enumerable streams use Orleans' pull model over unary RPC calls. Polls can overlap ordinary
  turns, and callers must dispose or cancel enumerations. Orphaned streams expire according to the
  configured server options.
- Observer references are client-local and connection-scoped. Delete references when finished and
  re-subscribe application state after a lost server; observer registrations are not durable.
- `GrainCancellationToken`, grain timers, persistence, and migration are unsupported. Use ordinary
  `CancellationToken` parameters where supported by the RPC contract.

## Composition and security

- Normal RPC registrations are keyed as `"rpc"` for coexistence with Orleans. Use the typed RPC
  accessors. Standalone aliases are only for an RPC-only container and must not be combined with
  Orleans in the same container.
- The RPC server-side grain factory cannot create client object references. Client-local observers
  are created through the RPC client factory.
- UDP security and application authorization are opt-in design decisions. The alpha defaults are
  not a production security policy; configure authentication, authorization, encryption, packet
  limits, and operational monitoring for the deployment.
