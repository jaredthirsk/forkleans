# HelloRpc

This is Granville RPC's front-door sample: three small projects show a reliable call, a
best-effort `[RpcMethod(DeliveryMode = Unreliable)]`, an observer callback, keyed RPC DI, and
deterministic shutdown. The contracts are generated from the same Orleans-shaped interfaces on
both sides; there is no handwritten wire protocol.

Prerequisites: the .NET 10 SDK and PowerShell 7 (`pwsh`). No .NET Aspire workload is required.
Run `pwsh granville/scripts/bootstrap.ps1` from the repository root to build the local packages,
configure the local feed, build this solution, and run the client against the server.

To run manually after packages are available:

```text
dotnet run --project HelloRpc.Server -- --exit-after-ms 60000
dotnet run --project HelloRpc.Client
```
