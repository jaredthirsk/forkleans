# Granville Space Shooter Demo

This is the advanced demonstration for Granville RPC. It combines Granville RPC over UDP for
real-time action-server traffic, stock Microsoft Orleans for clustered world coordination, Blazor
Server for the browser UI, and .NET Aspire for orchestration. Start with
[HelloRpc](../HelloRpc/README.md) if you want the smallest working example.

## Architecture

### Components

1. **Shooter.Silo** - Orleans cluster (single node) with Web API
   - Manages world grid assignments
   - Tracks player state
   - Coordinates action servers

2. **Shooter.ActionServer** - Granville RPC server + Orleans client
   - Runs physics simulation for assigned grid squares
   - Handles real-time player input via UDP
   - Manages enemies and combat

3. **Shooter.Client** - Blazor Server web application
   - Canvas-based game rendering
   - Keyboard input handling
   - Connects to action servers via Granville RPC

4. **Shooter.Shared** - Common models and interfaces

## Prerequisites

- .NET 10 SDK
- A locally built Granville package feed, or the published `Granville.Rpc.*` packages when
  publication is complete
- .NET Aspire workload: `dotnet workload install aspire`

## Running the Demo

### Option 1: Using .NET Aspire (Recommended)

1. From the repository root, prepare the package feed and build the samples:
   ```powershell
   pwsh granville/scripts/build.ps1 -Samples
   ```

2. Run the Aspire AppHost:
   ```bash
   dotnet run --project Shooter.AppHost
   ```

3. Open the Aspire dashboard (URL shown in console)

4. The AppHost will start:
   - 1 Orleans Silo
   - 2 ActionServer instances
   - Shooter.Client (Blazor Server web app, http://localhost:5200)

### Option 2: Manual Start

1. Start the Orleans Silo:
   ```bash
   dotnet run --project Shooter.Silo
   ```

2. Start one or more ActionServers:
   ```bash
   dotnet run --project Shooter.ActionServer
   ```

3. Run the client:
   ```bash
   dotnet run --project Shooter.Client
   ```

## Gameplay

- Enter your name and click "Connect"
- Use **WASD** keys to move
- Press **Space** to shoot
- Avoid enemies and their bullets
- The game world is distributed across multiple action servers

## Configuration

### Silo URL
The ActionServers need to know where the Orleans Silo is running. This is configured via:
- Environment variable: `Orleans__SiloUrl` (handled automatically by Aspire)
- appsettings.json: `Orleans:SiloUrl` (default: https://localhost:7071)

### Local NuGet Feed
For a repository checkout, `NuGet.config` includes the local Granville feed:
```xml
<packageSources>
  <add key="LocalGranville" value="../../../Artifacts/Release" />
</packageSources>
```

## Architecture Notes

### Distributed World Management
- The game world is divided into grid squares
- Each ActionServer is assigned one or more grid squares
- Players are automatically assigned to the correct ActionServer based on position

### Networking
- The Orleans silo uses its own Orleans networking and HTTP endpoints for cluster/world coordination.
- ActionServers use Granville RPC over UDP for real-time game data.
- The browser-facing client and silo discovery may use HTTP/HTTPS; that is application plumbing,
  not the Granville RPC transport.

### Reusable Components
The Blazor components (GameCanvas, GameControls) are designed to be reusable for:
- Web-based spectator views
- Different UI frameworks
- Future game projects

## Troubleshooting

1. **Build errors**: Ensure all Orleans packages have the `Microsoft.` prefix
2. **Connection issues**: Check firewall settings for UDP traffic
3. **Aspire issues**: Ensure the Aspire workload is installed
4. **Package not found**: Verify local NuGet feed configuration

## Alpha limitations

This sample is a stress/demo application, not a production deployment recipe. Granville RPC is not
an Orleans cluster and does not supply Orleans membership, placement, persistence, reminders,
transactions, or Orleans streams. Normal RPC services are keyed as `"rpc"` when co-hosted with
Orleans. Use LiteNetLib: the referenced Ruffles package currently fails fast at `UseRuffles()`.
Shooter still has gameplay-level issues tracked under [`issues/`](issues/), and its hand-written
game/HTTP orchestration should not be mistaken for core RPC guarantees. See
[Differences from Orleans](../../../src/Rpc/docs/Differences-from-Orleans.md).
