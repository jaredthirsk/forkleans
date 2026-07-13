# Granville RPC

Granville RPC is a public-alpha UDP RPC runtime for .NET 10. It reuses the official
`Microsoft.Orleans.*` 10.2.1 packages for generated contracts and serialization while shipping its
own `Granville.Rpc.*` runtime and transport packages. Normal registration uses keyed DI (`"rpc"`)
so an application can keep stock Orleans services and RPC services in the same container.

Start with the [HelloRpc sample](https://github.com/jaredthirsk/forkleans/tree/main/granville/samples/HelloRpc)
and read [Differences from Orleans](https://github.com/jaredthirsk/forkleans/blob/main/src/Rpc/docs/Differences-from-Orleans.md)
before use.

Granville RPC is not an Orleans cluster: membership, placement, persistence, reminders, transactions,
Orleans streams, and Orleans server-to-server messaging are outside this runtime. It is alpha software;
LiteNetLib is the supported transport, while `UseRuffles()` currently fails fast. The RPC activation
and concurrency differences are documented explicitly, including genuinely concurrent
`[Reentrant]`/`[AlwaysInterleave]` calls.

Granville RPC is MIT-licensed and not affiliated with Microsoft.
