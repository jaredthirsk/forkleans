# HelloRpc

This is Granville RPC's front-door sample: three small projects show a reliable call, a
best-effort `[RpcMethod(DeliveryMode = Unreliable)]`, an observer callback, keyed RPC DI, and
deterministic shutdown. The contracts are generated from the same Orleans-shaped interfaces on
both sides; there is no handwritten wire protocol.

Prerequisites: the .NET 10 SDK and PowerShell 7 (`pwsh`). No .NET Aspire workload is required.
Run `pwsh granville/scripts/bootstrap.ps1` from the repository root to build the local packages
into `Artifacts/Release`, build this solution, and run the client against the server. That
repository-local feed is retained for the manual commands below. Bootstrap uses temporary NuGet
package, HTTP-cache, and plugin-cache directories so it also works when a managed environment
makes the usual home-directory cache read-only.

To run manually after packages are available, use two terminals and start in this directory:

```text
cd granville/samples/HelloRpc
dotnet run --project HelloRpc.Server/HelloRpc.Server.csproj -- --exit-after-ms 60000
```

In the second terminal:

```text
cd granville/samples/HelloRpc
dotnet run --project HelloRpc.Client/HelloRpc.Client.csproj
```

If your environment cannot write the default NuGet locations, set these variables in each
terminal before running the commands (PowerShell example):

```powershell
$env:NUGET_PACKAGES = Join-Path $env:TEMP "granville-nuget-packages"
$env:NUGET_HTTP_CACHE_PATH = Join-Path $env:TEMP "granville-nuget-http-cache"
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $env:TEMP "granville-nuget-plugins"
```

## Alpha scope

HelloRpc demonstrates Granville RPC semantics, not a full Orleans cluster. Calls use UDP, normal
RPC registration is keyed as `"rpc"`, and the sample uses LiteNetLib because `UseRuffles()` is
currently unsupported. Generated contracts, serialization, observers, and the reliable/unreliable
delivery choices are Orleans-shaped; membership, placement, persistence, reminders, transactions,
and Orleans streams are not provided by this runtime. See
[Differences from Orleans](../../../src/Rpc/docs/Differences-from-Orleans.md) for the complete
compatibility contract.
