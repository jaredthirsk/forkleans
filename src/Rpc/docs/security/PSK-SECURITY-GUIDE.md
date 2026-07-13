# Granville RPC PSK Security - How-To Guide

**Last Updated**: 2026-07-13
**Package**: `Granville.Rpc.Security`

This guide explains how to use the Pre-Shared Key (PSK) security features in Granville RPC.

## Overview

Granville RPC Security provides transport-layer encryption using AES-256-GCM with Pre-Shared Keys.
It protects traffic on connections which complete the PSK handshake. The current transport also
passes through non-PSK traffic when a connection does not begin a valid handshake, so configuring
`UsePskEncryption()` alone does not guarantee that every UDP packet is encrypted.

**Security Flow**:
1. Client authenticates via HTTP (gets session key from Orleans grain)
2. Client connects to ActionServer via UDP
3. Challenge-response handshake establishes encrypted channel
4. Traffic on that established PSK session is AES-256-GCM encrypted; non-PSK connections are
   currently passed through by the transport decorator

## Installation

Add the `Granville.Rpc.Security` NuGet package to your project:

```xml
<PackageReference Include="Granville.Rpc.Security" />
```

Add the using statement:

```csharp
using Granville.Rpc.Security;
```

## Quick Start

### Option 1: Development Mode (No Security)

For local development, explicitly disable security with a logged warning:

```csharp
// Server (ActionServer)
builder.Host.UseOrleansRpc(rpcBuilder =>
{
    rpcBuilder.UseLiteNetLib();  // currently supported transport
    rpcBuilder.UseNoSecurity();  // Logs warning at startup
});

// Client
hostBuilder.UseOrleansRpcClient(rpcBuilder =>
{
    rpcBuilder.ConnectTo(host, port);
    rpcBuilder.UseLiteNetLib();
    rpcBuilder.UseNoSecurity();
});
```

This will log:
```
[SECURITY] Transport security is DISABLED. Traffic will be unencrypted. Do NOT use in production or over untrusted networks.
```

### Option 2: PSK Mode (Use an Admission Policy for Production)

Use PSK encryption for connections which require transport confidentiality:

> **Important:** `UsePskEncryption()` does not reject non-PSK clients. The current decorator marks a
> connection which does not perform a valid handshake as pass-through and delivers its traffic
> unencrypted. If an endpoint must be encrypted-only, add a separate application-level admission
> control; this package does not currently provide that enforcement switch.

**Server-side** (ActionServer):

```csharp
builder.Host.UseOrleansRpc(rpcBuilder =>
{
    rpcBuilder.UseLiteNetLib();

    rpcBuilder.UsePskEncryption(options =>
    {
        options.IsServer = true;
        options.PskLookup = async (playerId, cancellationToken) =>
        {
            // Resolve the key through an already-initialized, host-owned session store.
            // Do not build a temporary service provider inside this callback.
            return await sessionStore.GetSessionKeyBytesAsync(playerId, cancellationToken);
        };
    });
});
```

**Client-side**:

```csharp
// After HTTP registration, you have SessionKey and PlayerId
var sessionKeyBytes = Convert.FromBase64String(sessionKey);

hostBuilder.UseOrleansRpcClient(rpcBuilder =>
{
    rpcBuilder.ConnectTo(host, port);
    rpcBuilder.UseLiteNetLib();

    rpcBuilder.UsePskEncryption(options =>
    {
        options.IsServer = false;
        options.PskIdentity = playerId;
        options.PskKey = sessionKeyBytes;
    });
});
```

## Illustrative Integration Pattern: Shooter-style Session and PSK

The following is an illustrative integration pattern, not a copy of the maintained Shooter sample.
The current sample uses `ClusterSecurityServiceHolder` and `PskLookupWithIdentity` so its lookup can
also populate the RPC authorization identity; see
[`Shooter.ActionServer/Program.cs`](../../../../granville/samples/Rpc/Shooter.ActionServer/Program.cs)
for that wiring. Adapt the session lookup and HTTP layer to the host application's service lifetime.

### Step 1: Create Session Grain Interface

```csharp
// Shooter.Shared/GrainInterfaces/IPlayerSessionGrain.cs
using Orleans;

namespace Shooter.Shared.GrainInterfaces;

public interface IPlayerSessionGrain : IGrainWithStringKey
{
    Task<PlayerSession> CreateSessionAsync(CreateSessionRequest request);
    Task<PlayerSession?> GetSessionAsync();
    Task<bool> ValidateSessionKeyAsync(byte[] providedKey);
    Task RevokeSessionAsync();
}

public record PlayerSession(
    string PlayerId,
    string PlayerName,
    UserRole Role,
    string SessionKey,      // Base64 encoded
    DateTime CreatedAt,
    DateTime ExpiresAt)
{
    public byte[] GetSessionKeyBytes() => Convert.FromBase64String(SessionKey);
    public bool IsExpired => DateTime.UtcNow >= ExpiresAt;
}

public record CreateSessionRequest
{
    [Id(0)]
    public required string PlayerName { get; init; }

    [Id(1)]
    public UserRole Role { get; init; } = UserRole.Guest;

    [Id(2)]
    public TimeSpan? SessionDuration { get; init; }
}

public enum UserRole : byte { Guest = 0, User = 1, Server = 2, Admin = 3 }
```

### Step 2: Implement Session Grain

```csharp
// Shooter.Silo/Grains/PlayerSessionGrain.cs
using System.Security.Cryptography;
using Orleans;
using Shooter.Shared.GrainInterfaces;

namespace Shooter.Silo.Grains;

public class PlayerSessionGrain : Grain, IPlayerSessionGrain
{
    private PlayerSession? _session;
    private readonly ILogger<PlayerSessionGrain> _logger;

    public PlayerSessionGrain(ILogger<PlayerSessionGrain> logger)
    {
        _logger = logger;
    }

    public Task<PlayerSession> CreateSessionAsync(CreateSessionRequest request)
    {
        var playerId = this.GetPrimaryKeyString();

        // Generate 256-bit random key
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        var sessionKey = Convert.ToBase64String(keyBytes);

        _session = new PlayerSession(
            PlayerId: playerId,
            PlayerName: request.PlayerName,
            Role: request.Role,
            SessionKey: sessionKey,
            CreatedAt: DateTime.UtcNow,
            ExpiresAt: DateTime.UtcNow.AddHours(4)
        );

        _logger.LogInformation("Created session for player {PlayerId}", playerId);
        return Task.FromResult(_session);
    }

    public Task<PlayerSession?> GetSessionAsync()
    {
        if (_session?.IsExpired == true)
        {
            _session = null;
        }
        return Task.FromResult(_session);
    }

    public Task<bool> ValidateSessionKeyAsync(byte[] providedKey)
    {
        if (_session == null || _session.IsExpired)
            return Task.FromResult(false);

        var storedKey = _session.GetSessionKeyBytes();
        return Task.FromResult(
            CryptographicOperations.FixedTimeEquals(storedKey, providedKey));
    }

    public Task RevokeSessionAsync()
    {
        _session = null;
        return Task.CompletedTask;
    }
}
```

### Step 3: HTTP Authentication Endpoint

```csharp
// In your HTTP controller or minimal API
app.MapPost("/api/world/players/register", async (
    PlayerRegistrationRequest request,
    IGrainFactory grainFactory) =>
{
    var playerId = Guid.NewGuid().ToString();

    // Create session with PSK
    var sessionGrain = grainFactory.GetGrain<IPlayerSessionGrain>(playerId);
    var session = await sessionGrain.CreateSessionAsync(new CreateSessionRequest
    {
        PlayerName = request.PlayerName,
        Role = UserRole.User
    });

    return new PlayerRegistrationResponse
    {
        PlayerId = playerId,
        PlayerName = request.PlayerName,
        SessionKey = session.SessionKey,
        SessionExpiresAt = session.ExpiresAt,
        // ... other fields
    };
});
```

### Step 4: ActionServer Configuration

```csharp
// Shooter.ActionServer/Program.cs
using Granville.Rpc.Security;

builder.Host.UseOrleansRpc(rpcBuilder =>
{
    rpcBuilder.ConfigureEndpoint(rpcPort);
    rpcBuilder.UseLiteNetLib();

    // Production: Enable PSK encryption
    rpcBuilder.UsePskEncryption(options =>
    {
        options.IsServer = true;
        options.PskLookup = async (playerId, ct) =>
        {
            // Use the application's already-built session/security service here.
            return await sessionStore.GetSessionKeyBytesAsync(playerId, ct);
        };
    });

    rpcBuilder.AddAssemblyContaining<GameGranule>();
});
```

### Step 5: Client Configuration

```csharp
// In your game client service
public async Task<bool> ConnectAsync(string playerName)
{
    // Step 1: HTTP registration
    var response = await _httpClient.PostAsJsonAsync(
        "/api/world/players/register",
        new { PlayerName = playerName });
    var registration = await response.Content.ReadFromJsonAsync<PlayerRegistrationResponse>();

    // Store session info
    _playerId = registration.PlayerId;
    _sessionKey = registration.SessionKey;
    _sessionExpiresAt = registration.SessionExpiresAt;

    // Step 2: Build RPC host with PSK
    var host = new HostBuilder()
        .UseOrleansRpcClient(rpcBuilder =>
        {
            rpcBuilder.ConnectTo(serverHost, serverPort);
            rpcBuilder.UseLiteNetLib();

            if (!string.IsNullOrEmpty(_sessionKey))
            {
                var keyBytes = Convert.FromBase64String(_sessionKey);
                rpcBuilder.UsePskEncryption(options =>
                {
                    options.IsServer = false;
                    options.PskIdentity = _playerId;
                    options.PskKey = keyBytes;
                });
            }
            else
            {
                // Fallback for development
                rpcBuilder.UseNoSecurity();
            }
        })
        .Build();

    await host.StartAsync();
    // ...
}
```

## Configuration Options

### DtlsPskOptions

| Property | Type | Description |
|----------|------|-------------|
| `IsServer` | `bool` | Whether this is server-side (true) or client-side (false) |
| `PskIdentity` | `string?` | Client only: Player ID sent during handshake |
| `PskKey` | `byte[]?` | Client only: Pre-shared key bytes (32 bytes recommended) |
| `PskLookup` | `Func<string, CancellationToken, Task<byte[]?>>?` | Server only: Callback to look up PSK by player ID |
| `HandshakeTimeoutMs` | `int` | Maximum time for handshake in milliseconds (default: 5000) |

## Security Architecture

### Handshake Protocol

```
Client                              Server
  |                                   |
  |--- HELLO (identity) ------------>|
  |                                   | Look up PSK via Orleans grain
  |<-- CHALLENGE (16 random bytes) ---|
  |                                   |
  | Compute HMAC-SHA256(challenge, PSK)
  |--- RESPONSE (HMAC) ------------->|
  |                                   | Verify HMAC
  |                                   | Derive session keys via HKDF
  |<-- ENCRYPTED (ack) --------------|
  |                                   |
  | Session established; traffic on this PSK session is encrypted
  |<=== ENCRYPTED DATA ==============|
```

### Cryptographic Details

- **Key Exchange**: Challenge-response with HMAC-SHA256
- **Key Derivation**: HKDF-SHA256 with challenge as salt
- **Encryption**: AES-256-GCM with 16-byte authentication tag
- **Nonces**: 12-byte nonces (8-byte sequence + 4-byte random)
- **Replay Protection**: Sequence number tracking with sliding window

### Key Derivation

From the PSK and challenge, two session keys are derived:

```csharp
var serverToClientKey = HKDF.DeriveKey(
    HashAlgorithmName.SHA256,
    psk,
    32,  // 256 bits
    challenge,
    Encoding.UTF8.GetBytes("server_to_client"));

var clientToServerKey = HKDF.DeriveKey(
    HashAlgorithmName.SHA256,
    psk,
    32,
    challenge,
    Encoding.UTF8.GetBytes("client_to_server"));
```

## Troubleshooting

### Common Issues

**1. "No transport factory configured"**

You must configure the supported transport (`UseLiteNetLib`) BEFORE calling `UsePskEncryption` or
`UseNoSecurity`. `UseRuffles()` is currently unsupported and throws `NotSupportedException` during
registration.

```csharp
// Correct order:
rpcBuilder.UseLiteNetLib();       // First: transport
rpcBuilder.UsePskEncryption(...); // Second: security

// Wrong order (will throw):
rpcBuilder.UsePskEncryption(...); // Error: no transport
rpcBuilder.UseLiteNetLib();
```

**2. Handshake Failures**

Check that:
- Client is sending the correct PlayerId
- Session grain has a valid, non-expired session
- PSK bytes match on both sides (no encoding issues)
- Clocks are reasonably synchronized (for session expiry)

Enable debug logging:
```csharp
builder.Logging.AddFilter("Granville.Rpc.Security", LogLevel.Debug);
```

**3. Session Expired**

Sessions expire after 4 hours by default. The client should:
- Check `SessionExpiresAt` before connecting
- Re-authenticate via HTTP if expired
- Handle the connection or authorization failure surfaced by the client. The package does not
  expose an `RpcStatus.Unauthenticated` API; current authorization-denial paths surface an
  exception whose message includes `Authorization denied`.

### Security Best Practices

1. **Use PSK encryption for production connections that require transport confidentiality** -
   `UseNoSecurity` is only for local development, and PSK configuration alone does not reject
   non-PSK clients
2. **Generate cryptographically random keys** - Use `RandomNumberGenerator.GetBytes(32)`
3. **Use secure key storage** - Don't log session keys, store securely in Orleans grains
4. **Implement session expiry** - Default 4 hours, configurable per your needs
5. **Monitor failed handshakes** - Could indicate attack attempts
6. **Use constant-time comparison** - Use `CryptographicOperations.FixedTimeEquals` for key validation

## API Reference

### Extension Methods

```csharp
// Server builder
public static IRpcServerBuilder UsePskEncryption(
    this IRpcServerBuilder builder,
    Action<DtlsPskOptions> configureOptions);

public static IRpcServerBuilder UseNoSecurity(
    this IRpcServerBuilder builder);

// Client builder
public static IRpcClientBuilder UsePskEncryption(
    this IRpcClientBuilder builder,
    Action<DtlsPskOptions> configureOptions);

public static IRpcClientBuilder UseNoSecurity(
    this IRpcClientBuilder builder);
```

### Message Types (Internal)

| Type | Value | Description |
|------|-------|-------------|
| MSG_HELLO | 0x01 | Client sends identity |
| MSG_CHALLENGE | 0x02 | Server sends random challenge |
| MSG_RESPONSE | 0x03 | Client sends HMAC response |
| MSG_ENCRYPTED | 0x10 | Encrypted application data |

## RPC Authorization

Beyond transport-layer encryption, Granville RPC also provides application-layer authorization to control which users can call which methods.

### Setting Up Authorization

Add authorization services to your DI container:

```csharp
// Development mode - allows anonymous by default, logs all decisions
builder.Services.AddRpcAuthorizationDevelopment();

// OR Production mode - requires authentication by default
builder.Services.AddRpcAuthorizationProduction();

// OR Custom configuration
builder.Services.AddRpcAuthorization(options =>
{
    options.EnableAuthorization = true;
    options.DefaultPolicy = DefaultAuthorizationPolicy.RequireAuthentication;
    options.EnforceClientAccessibleAttribute = true;
    options.LogAuthorizationDecisions = false;
});
```

### Authorization Attributes

Apply these attributes to grain interfaces and methods:

| Attribute | Usage | Description |
|-----------|-------|-------------|
| `[Authorize]` | Interface/Method | Requires authenticated user |
| `[AllowAnonymous]` | Method | Allows unauthenticated access (overrides `[Authorize]`) |
| `[RequireRole(UserRole.X)]` | Interface/Method | Requires minimum role level |
| `[ServerOnly]` | Interface/Method | Only server components can call |
| `[ClientAccessible]` | Interface | Mark grain as accessible by clients (when strict mode enabled) |

### Example: Shooter Game Interfaces

```csharp
using Granville.Rpc.Security;

// Player grain - accessible to clients, but some methods are server-only
[ClientAccessible]
[Authorize]
public interface IPlayerGrain : IGrainWithStringKey
{
    // Anyone authenticated can read info
    Task<PlayerInfo> GetInfo();

    // Players can update their own position
    Task UpdatePosition(Vector2 position, Vector2 velocity);

    // Only servers can deal damage
    [ServerOnly]
    Task TakeDamage(float damage);

    // Only servers can update health
    [ServerOnly]
    Task UpdateHealth(float health);
}

// Session grain - only servers can access
[ServerOnly]
public interface IPlayerSessionGrain : IGrainWithStringKey
{
    Task<PlayerSession> CreateSessionAsync(CreateSessionRequest request);
    Task<PlayerSession?> GetSessionAsync();
}

// Stats grain - mixed access
[Authorize]
public interface IStatsCollectorGrain : IGrainWithIntegerKey
{
    // Servers report stats
    [ServerOnly]
    Task ReportZoneDamageStats(string serverId, ZoneDamageReport report);

    // Anyone authenticated can read stats
    [ClientAccessible]
    Task<List<PlayerDamageStats>> GetTopPlayersByDamageDealt(int count = 10);
}
```

### Role Hierarchy

Roles are compared using `>=` semantics:

```
Anonymous (0) < Guest (1) < User (2) < Server (3) < Admin (4)
```

A `[RequireRole(User)]` check allows User, Server, and Admin roles.

### Integrating with PSK Encryption

When using PSK encryption with user identity:

```csharp
// Server-side: Use PskLookupWithIdentity to populate user identity
rpcBuilder.UsePskEncryption(options =>
{
    options.IsServer = true;
    options.PskLookupWithIdentity = async (playerId, ct) =>
    {
        var sessionGrain = grainFactory.GetGrain<IPlayerSessionGrain>(playerId);
        var session = await sessionGrain.GetSessionAsync();
        if (session == null) return null;

        return new PskLookupResult
        {
            Psk = session.GetSessionKeyBytes(),
            User = new RpcUserIdentity
            {
                UserId = session.PlayerId,
                UserName = session.PlayerName,
                Role = (Granville.Rpc.Security.UserRole)session.Role,
                AuthenticatedAt = session.CreatedAt
            }
        };
    };
});
```

### Accessing Security Context in Grain Methods

Use `RpcSecurityContext` to access the current user:

```csharp
using Granville.Rpc.Security.Authorization;

public class MyGrain : Grain, IMyGrain
{
    public Task DoSomething()
    {
        // Access current user
        var user = RpcSecurityContext.CurrentUser;
        if (user != null)
        {
            _logger.LogInformation("Request from {UserId} with role {Role}",
                user.UserId, user.Role);
        }

        // Check authentication
        if (!RpcSecurityContext.IsAuthenticated)
        {
            throw new UnauthorizedAccessException("User not authenticated");
        }

        // Get other context
        var connectionId = RpcSecurityContext.ConnectionId;
        var remoteEndpoint = RpcSecurityContext.RemoteEndpoint;
        var requestId = RpcSecurityContext.RequestId;

        // ... do work
    }
}
```

### Custom Authorization Filters

Implement `IRpcAuthorizationFilter` for custom logic:

```csharp
public class RateLimitAuthorizationFilter : IRpcAuthorizationFilter
{
    public int Order => 100; // Run after default filter

    public async Task<AuthorizationResult> AuthorizeAsync(
        RpcAuthorizationContext context,
        CancellationToken cancellationToken)
    {
        // Check rate limit for this user/method combination
        var key = $"{context.User?.UserId}:{context.Method.Name}";
        if (await _rateLimiter.IsExceededAsync(key))
        {
            return AuthorizationResult.Fail("Rate limit exceeded", "RateLimit");
        }
        return AuthorizationResult.Success();
    }
}

// Register in DI
services.AddRpcAuthorizationFilter<RateLimitAuthorizationFilter>();
```

## Related Documentation

- [PSK Architecture Plan](roadmap/PSK-ARCHITECTURE-PLAN.md) - Detailed design document
- [Security Roadmap](roadmap/SECURITY-RECAP.md) - Implementation progress
- [Threat Model](THREAT-MODEL.md) - Security risk analysis
- [Authorization Filter Plan](roadmap/AUTHORIZATION-FILTER-PLAN.md) - Authorization implementation details
