# Granville RPC

Granville RPC is a public-alpha UDP RPC runtime for .NET 10 applications which want Orleans-shaped
grain contracts without running an Orleans cluster on the real-time path. It uses the official
`Microsoft.Orleans.*` 10.2.1 packages for contracts, generated invokables, serialization, and
code-generation integration. The Granville assemblies and packages are named `Granville.Rpc.*`.

> **Alpha warning:** this is not an Orleans transport replacement and it is not production-ready
> cluster infrastructure. Read [Differences from Orleans](docs/Differences-from-Orleans.md) and
> [LIMITATIONS.md](docs/LIMITATIONS.md) before evaluating it.

## What it is

- Direct client-to-server RPC over a configured UDP endpoint, currently supported through LiteNetLib.
- Orleans-generated invokables serialized as one value, so method identity and typed arguments come
  from the generated contract rather than a Granville ordinal method table.
- Per-activation serial turns, lifecycle hooks, idle collection, generated pull-based
  `IAsyncEnumerable<T>` calls, observer callbacks, reconnection, and per-method delivery modes.
- Keyed DI (`"rpc"`) for Orleans-shaped services, allowing an RPC host to select its own
  `IGrainFactory` and manifest services when it shares a container with Orleans.

## What it is not

Granville RPC is not an Orleans cluster. It does not provide membership, placement, persistence,
reminders, transactions, Orleans streams, or Orleans server-to-server messaging. It does not make
UDP calls into HTTP calls: a sample may use HTTP for a web UI or application discovery, but the RPC
transport itself is UDP. RPC `[Reentrant]` and `[AlwaysInterleave]` calls run genuinely concurrently,
which is a deliberate difference from Orleans' single-threaded interleaving contract; grain code
using those attributes must be thread-safe.

## Packages

Install only the packages needed by the application:

| Package | Use |
|---|---|
| `Granville.Rpc.Sdk` | RPC attributes and code-generation contract types |
| `Granville.Rpc.Abstractions` | Shared RPC contracts and options |
| `Granville.Rpc.Client` | Client host and grain references |
| `Granville.Rpc.Server` | Server host and activations |
| `Granville.Rpc.Transport.LiteNetLib` | Supported UDP transport |
| `Granville.Rpc.Security` | Optional transport security components |
| `Granville.Rpc.Transport.Ruffles` | Reserved package; `UseRuffles()` currently fails fast and is not supported |

The package version follows the Orleans line with a Granville revision, currently `10.2.1.2`.
Package metadata and non-pushing publication tooling are present; a maintainer must inspect the
resulting packages and publish them manually when ready. This repository does not publish
automatically.

## Quick start

The maintained, runnable quick start is [HelloRpc](../../granville/samples/HelloRpc/README.md).
It demonstrates a reliable call, an explicitly unreliable method, an observer callback, keyed RPC
DI, and clean shutdown. From the repository root:

```powershell
pwsh granville/scripts/bootstrap.ps1
```

For a package consumer, the shape is:

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.UseOrleansRpc(rpc =>
{
    rpc.ConfigureEndpoint(40000);
    rpc.UseLiteNetLib();
    rpc.AddAssemblyContaining<IHelloGrain>();
    rpc.AddAssemblyContaining<HelloGrain>();
});

using var host = builder.Build();
await host.RunAsync();
```

On a client, use `UseOrleansRpcClient`, call `ConnectTo("127.0.0.1", 40000)`, and resolve the
RPC factory explicitly:

```csharp
var rpcFactory = host.Services.GetRequiredRpcGrainFactory();
var grain = rpcFactory.GetGrain<IHelloGrain>("front-door");
var reply = await grain.SayHello("developer");
```

Use the normal keyed registration when Orleans is also present. `UseOrleansRpcStandalone` and
`UseOrleansRpcClientStandalone` are only for RPC-only containers which need unkeyed compatibility
aliases; do not use standalone mode in a container which also configures Orleans.

## Documentation

- [Differences from Orleans](docs/Differences-from-Orleans.md) — the first document to read when
  deciding whether RPC semantics fit an application.
- [Activation semantics](docs/ACTIVATION-SEMANTICS.md)
- [Connection resilience](docs/CONNECTION-RESILIENCE.md)
- [Async enumerable streaming](docs/ASYNC-ENUMERABLE-STREAMING.md)
- [Observers](docs/OBSERVERS.md)
- [Security overview](docs/security/README.md)
- [Historical implementation notes](docs/historical/README.md)

The old benchmark and hot-path notes are retained under `docs/historical/`. They are not current
performance evidence and should not be used as throughput or latency guarantees.

Granville RPC is MIT-licensed and is not affiliated with or endorsed by Microsoft.
