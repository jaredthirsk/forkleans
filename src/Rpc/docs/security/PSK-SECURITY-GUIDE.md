# Granville RPC PSK Security - How-To Guide

**Last Updated**: 2026-07-13
**Package**: `Granville.Rpc.Security`

This guide explains how to use the Pre-Shared Key (PSK) security features in Granville RPC.

## Overview

Granville RPC Security provides transport-layer encryption using AES-256-GCM with Pre-Shared Keys.
`UsePskEncryption()` is encrypted-only and fail-closed by default: a physical connection is not
exposed to RPC code, and application data is neither sent nor delivered, until both peers complete
the PSK v2 handshake.

**Security Flow**:
1. Client authenticates via HTTP (gets session key from Orleans grain)
2. Client connects to ActionServer via UDP
3. A four-flight handshake mutually authenticates the client and server
4. Traffic on the established session is encrypted with directional AES-256-GCM keys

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

### Option 2: PSK Mode (Encrypted-Only Default)

Use PSK encryption for transport confidentiality and mutual possession-of-key authentication.
Plaintext, malformed frames, unsupported protocol versions, premature encrypted records, and
application sends before authentication are rejected by default.

**Server-side** (ActionServer):

```csharp
builder.Host.UseOrleansRpc(rpcBuilder =>
{
    rpcBuilder.UseLiteNetLib();

    rpcBuilder.UsePskEncryption(options =>
    {
        options.IsServer = true;
        options.ReplayWindowSize = 256; // Default; tune for expected UDP jitter/reordering.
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
        // AllowUnencrypted remains false.
    });
});
```

### Insecure Mixed-Mode Migration

> **DANGER — INSECURE:** `AllowUnencrypted = true` admits unauthenticated plaintext. Anyone on the
> path can observe and modify that traffic, and the plaintext peer has not proved any identity. Use
> it only for a short migration on a separately restricted endpoint, never as a secure-protocol
> compatibility switch, and remove it as soon as every peer supports PSK v2.

```csharp
rpcBuilder.UsePskEncryption(options =>
{
    options.IsServer = true;
    options.AllowUnencrypted = true; // INSECURE migration only; default is false.
    options.PskLookup = sessionStore.GetSessionKeyBytesAsync;
});
```

This policy is configured locally; a peer cannot negotiate it on. Selection is sticky for the
connection: only a first frame which is not recognizable PSK protocol traffic can select plaintext
pass-through. Once a connection sends any PSK frame—including the retired v1 frame types—a
malformed frame or failed proof is terminal and can never fall back to plaintext. Runtime startup
and connection-selection warnings include `INSECURE` when this option is enabled. Mixed mode makes
no active-downgrade-resistance claim for a would-be plaintext connection.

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
        // Secure default: plaintext clients are not admitted.
        options.AllowUnencrypted = false;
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
                // Never silently downgrade a production connection.
                throw new InvalidOperationException("A PSK session is required.");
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
| `AllowUnencrypted` | `bool` | **INSECURE migration-only:** admit unauthenticated plaintext; default `false` |
| `PskIdentity` | `string?` | Client only: non-empty claimed identity, at most 256 UTF-8 bytes; visible on the wire |
| `PskKey` | `byte[]?` | Client only: cryptographically random PSK; at least 16 bytes, 32 bytes recommended |
| `PskLookup` | `Func<string, CancellationToken, Task<byte[]?>>?` | Server only: Callback to look up PSK by player ID |
| `PskLookupWithIdentity` | `Func<string, CancellationToken, Task<PskLookupResult?>>?` | Server only: Callback returning a PSK and RPC authorization identity |
| `HandshakeTimeoutMs` | `int` | Maximum time for handshake in milliseconds (default: 5000) |
| `ReplayWindowSize` | `int` | Receive replay window in packets (default: 256; valid range: 1-4096) |

## Security Architecture

### Handshake Protocol

```
Client                              Server
  |                                   |
  |--- ClientHello ----------------->|  identity + fresh clientNonce
  |                                   | Look up PSK via Orleans grain
  |<-- ServerChallenge --------------|  fresh serverNonce + serverProof
  |    Verify serverProof             |
  |--- ClientResponse -------------->|  clientProof
  |                                   | Verify clientProof
  |<-- ServerFinished ---------------|  serverConfirmation
  |    Verify serverConfirmation      |
  |                                   |
  | Mutually authenticated session established on both endpoints
  |<=== ENCRYPTED DATA ==============|
```

Every handshake frame has a canonical header:

```
[magic "GRPS": 4][version: 1][message type: 1][payload length, big-endian: 2][payload]
```

The exact frames—including the identity, version, both fresh 32-byte random nonces, and preceding
proofs—form the transcript. The server proof, client proof, and final server confirmation use
distinct protocol- and role-specific labels. Each is HMAC-SHA256 over its applicable transcript
hash using HKDF-SHA256-derived proof material and is compared in fixed time. The client verifies the
server before sending its proof, and does not complete `ConnectAsync` or raise
`ConnectionEstablished` until it verifies `ServerFinished`.

Handshake state is connection-scoped. Each physical connection has its own phase, transcript,
completion source, deadline/cancellation source, key lookup, and eventual session. Late lookup
results and stale close events are generation-checked, so one concurrent or replaced connection
cannot authenticate, fail, or remove another.

### Cryptographic Details

- **Mutual authentication**: Transcript-bound HMAC-SHA256 proofs with role-separated HKDF labels
- **Freshness**: Independent 32-byte client and server nonces from the system CSPRNG
- **Key Derivation**: HKDF-SHA256 over the PSK, both nonces, and completed transcript
- **Encryption**: AES-256-GCM with 16-byte authentication tag
- **Traffic separation**: Independent client-to-server and server-to-client keys and nonce bases
- **Record nonces**: 12-byte per-direction nonce base XOR the padded authenticated 64-bit sequence
- **Replay protection**: Bitmap-backed sliding receive window, configurable from 1 to 4096 packets

The implementation deliberately uses a small custom protocol; it is not DTLS/TLS wire-compatible
and provides no forward secrecy. Possession of a shared PSK authenticates membership in that PSK
relationship, not a globally unique server identity. The claimed identity is sent in cleartext.

PSK v2 is intentionally wire-incompatible with the retired handshake. Upgrade both secure
endpoints together. `AllowUnencrypted` is not a compatibility mechanism for old secure peers.

### Encrypted Record Format

After authentication, every application packet has this exact layout:

```
[type/version: 1][sequence, big-endian: 8][ciphertext: N][AES-GCM tag: 16]
```

The first 9 bytes are AES-GCM associated data (AAD), so changing the type/version or sequence
invalidates the tag. The sequence starts at 1 and is also used to derive the deterministic
directional nonce. The 12-byte nonce is therefore **not transmitted**, making total record overhead
`1 + 8 + 16 = 25` bytes instead of the legacy 37 bytes. Sequence exhaustion fails the send and
requires a new session rather than risking nonce reuse.

`ReplayWindowSize` defaults to 256 packets. A previously unseen authenticated record may arrive out
of order while it remains within that window, which tolerates normal UDP jitter and reordering.
Exact duplicates and records older than the window are dropped. Authentication happens before the
window advances, so a forged high sequence cannot push legitimate packets out of the window.

Choose the smallest window which safely covers measured reordering on your network. A larger value
uses slightly more session memory; a value which is too small presents as loss or lag when authentic
packets arrive late.

### Hot-Path Performance

Run the reproducible BenchmarkDotNet comparison from the repository root:

```powershell
pwsh granville/benchmarks/scripts/run-psk-record-benchmark.ps1
```

The benchmark encrypts and decrypts a 256-byte payload. ShortRun results measured on .NET 10.0.9
with an AMD Ryzen AI MAX+ 395 compare a faithful legacy 37-byte implementation, which constructs
AES-GCM instances and arrays for each packet, with the current cached, span-based session path:

| Path | Mean encrypt + decrypt | Standard deviation | Managed allocation per operation |
|------|------------------------|--------------------|----------------------------------|
| Legacy | 2.453 us | 0.075 us | 704 B |
| Current | 0.983 us | 0.010 us | 0 B |

That measurement is approximately 2.50 times faster (59.9% lower mean time) and removes 704 bytes
of allocation per encrypt/decrypt operation. Results vary by CPU and runtime; use the command above
to measure the deployment target.

### PSK Provisioning and Lifetime

- Generate PSKs with a cryptographically secure random source. At least 128 bits are required;
  `RandomNumberGenerator.GetBytes(32)` is recommended. A captured proof transcript permits offline
  guessing when the PSK is derived from a password or otherwise has low entropy.
- Treat the cleartext identity as a lookup hint, not a secret. Do not place credentials or personal
  data in it.
- Deliver PSKs over an authenticated, confidential channel, never log them, and store them in a
  protected session store.
- Give sessions finite lifetimes and revoke/rotate keys on logout, compromise, or authorization
  change. Reconnect to establish new traffic keys after rotation.
- A PSK is copied into transport-owned buffers. Those copies and derived secrets are erased on
  failure, close, replacement, stop, and disposal; application code remains responsible for its own
  key buffer and storage lifetime.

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
- Both endpoints run the PSK v2 implementation; the retired wire format is incompatible
- Clocks are reasonably synchronized (for session expiry)

Authentication failures intentionally expose only a generic error to the peer. A wrong PSK or
invalid server proof fails the client's `ConnectAsync` with `AuthenticationException`; it does not
downgrade the connection or wait for the general timeout.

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

1. **Keep production endpoints encrypted-only** - Leave `AllowUnencrypted` at its secure `false`
   default; `UseNoSecurity` is for isolated local development only
2. **Generate high-entropy keys** - Use at least 16 random bytes; 32 bytes from
   `RandomNumberGenerator.GetBytes(32)` is recommended
3. **Use secure key storage and delivery** - Never log PSKs; provision them over an authenticated,
   confidential channel
4. **Implement expiry, revocation, and rotation** - Reconnect after changing a PSK so new traffic
   material is established
5. **Tune and monitor the replay window** - Keep the default 256 unless measured UDP reordering
   requires a different value; investigate replay and authentication-failure logs
6. **Separate migration traffic** - If plaintext support is unavoidable, use a separately restricted
   endpoint and remove `AllowUnencrypted = true` promptly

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
| `ClientHello` | 0x01 | Client sends identity and fresh client nonce |
| `ServerChallenge` | 0x02 | Server sends fresh nonce and transcript-bound server proof |
| `ClientResponse` | 0x03 | Client sends its role-separated transcript proof |
| `ServerFinished` | 0x04 | Server confirms it accepted the client proof |
| `EncryptedRecord` | 0x21 | PSK v2 encrypted application record |
| `Error` | 0xFF | Small generic handshake error |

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
