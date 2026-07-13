# Granville RPC Security Documentation

Welcome to the security documentation for Granville RPC. This index helps you find the right document for your needs.

## Status

**Current Security Level**: PSK transport encryption and optional RPC authorization are implemented;
rate limiting, input validation, encrypted-only admission, and broader production hardening are not
provided by the package. PSK encrypts connections which complete the handshake, but the current
transport also passes through non-PSK traffic on connections which do not start a valid handshake.

| Component | Status | Notes |
|-----------|--------|-------|
| Transport Encryption (PSK) | **Implemented** | AES-256-GCM for sessions which complete the PSK handshake; non-PSK pass-through is still supported |
| Session key lookup | **Application integration** | The host supplies the PSK lookup callback; session storage is outside this package |
| HTTP authentication | **Application integration** | The sample can issue identities/session keys; this package does not provide an HTTP endpoint |
| `UseNoSecurity()` | **Implemented** | For development only |
| `UsePskEncryption()` | **Implemented** | Encrypts successful PSK sessions; does not by itself reject plaintext/non-PSK traffic |
| Authorization | **Implemented** | Attribute-based policies and custom filters; see the authorization guide and tests |
| Rate Limiting | Not provided | Use an application or transport-level control |
| Input Validation | Not provided | Validate application payloads in grain code or filters |

See [roadmap/SECURITY-RECAP.md](roadmap/SECURITY-RECAP.md) for planned hardening work. Its phase
table is a roadmap, not a statement that every listed security feature is in this package.

---

## Guides

Practical how-to documentation for implementing security features.

| Guide | Description | Audience |
|-------|-------------|----------|
| [PSK-SECURITY-GUIDE.md](PSK-SECURITY-GUIDE.md) | **Start here!** How to use PSK encryption and UseNoSecurity | Developers |
| [IMPLEMENTATION-GUIDE.md](IMPLEMENTATION-GUIDE.md) | Future/aspirational security APIs (not yet implemented) | Architects |
| [SECURITY-SERIALIZATION-GUIDE.md](SECURITY-SERIALIZATION-GUIDE.md) | Safe deserialization practices | Developers |

### Quick Start

**For development** (local testing only):
```csharp
using Granville.Rpc.Security;

rpcBuilder.UseLiteNetLib();
rpcBuilder.UseNoSecurity();  // Logs warning at startup
```

**For production**:
```csharp
using Granville.Rpc.Security;

rpcBuilder.UseLiteNetLib();
rpcBuilder.UsePskEncryption(options =>
{
    options.IsServer = true;
    options.PskLookup = async (playerId, ct) =>
    {
        var grain = grainFactory.GetGrain<IPlayerSessionGrain>(playerId);
        var session = await grain.GetSessionAsync();
        return session?.GetSessionKeyBytes();
    };
});
```

`UsePskEncryption()` is not an encrypted-only admission policy: the transport currently passes
through clients which do not perform a valid PSK handshake. If plaintext or non-PSK clients must be
rejected, add an application-level admission control around the endpoint; configuring this decorator
alone does not provide that guarantee.

See [PSK-SECURITY-GUIDE.md](PSK-SECURITY-GUIDE.md) for complete examples.

---

## Reference

In-depth technical documentation and design documents.

| Document | Description |
|----------|-------------|
| [THREAT-MODEL.md](THREAT-MODEL.md) | Security risk analysis and threat categories |
| [SECURITY-CONCERNS.md](SECURITY-CONCERNS.md) | Catalog of potential vulnerabilities |
| [AUTHENTICATION-DESIGN.md](AUTHENTICATION-DESIGN.md) | Authentication architecture design |
| [AUTHORIZATION-DESIGN.md](AUTHORIZATION-DESIGN.md) | Role-based access control design |

### Key Security Concepts

- **PSK (Pre-Shared Key)**: A host-supplied session key, used to encrypt UDP traffic after a
  connection completes the PSK handshake
- **Session Grain**: An application-level Orleans grain that can store a player's session and PSK
- **Transport Decorator**: PSK security wraps the configured LiteNetLib transport; Ruffles is
  currently unsupported and `UseRuffles()` fails fast.
- **Challenge-Response**: Handshake protocol to establish an encrypted channel; it does not prevent
  the current transport from passing through non-PSK traffic

---

## Roadmap

Planning documents for security implementation.

| Document | Description |
|----------|-------------|
| [roadmap/SECURITY-RECAP.md](roadmap/SECURITY-RECAP.md) | **Master roadmap** - 15-phase implementation plan |
| [roadmap/PSK-ARCHITECTURE-PLAN.md](roadmap/PSK-ARCHITECTURE-PLAN.md) | Detailed PSK design (Phases 1-3) |
| [roadmap/DESERIALIZATION-SAFETY-PLAN.md](roadmap/DESERIALIZATION-SAFETY-PLAN.md) | Type whitelisting plan |
| [roadmap/DDOS-RESOURCE-EXHAUSTION-PLAN.md](roadmap/DDOS-RESOURCE-EXHAUSTION-PLAN.md) | Rate limiting plan |

### Implementation Phases

| Phase | Description | Status |
|-------|-------------|--------|
| 1 | HTTP Auth & Session Grains | **Complete** |
| 2 | PSK Transport Layer | **Complete** |
| 3 | Security Mode Configuration | **Complete** |
| 4 | RPC Call Context Integration | **Implemented** |
| 5 | Basic Authorization Attributes | **Implemented** |
| 6 | Role System and Hierarchy | **Implemented** |
| 7 | Grain Access Control | **Implemented** |
| 8 | Rate Limiting (Per-IP) | Not Started |
| 9 | Rate Limiting (Per-User) | Not Started |
| 10 | Type Whitelisting | Not Started |
| 11 | Input Validation Framework | Not Started |
| 12 | Security Event Logging | Not Started |
| 13 | Session Management | Application-specific; not provided by this package |
| 14 | Anti-Cheat Foundation | Not Started |
| 15 | Production Hardening | Not Started |

---

## Source Code

Key files in the `Granville.Rpc.Security` package:

```
src/Rpc/Orleans.Rpc.Security/
├── Orleans.Rpc.Security.csproj
├── Configuration/
│   └── DtlsPskOptions.cs          # PSK configuration options
├── Transport/
│   ├── PskEncryptedTransport.cs   # Transport decorator
│   ├── PskEncryptedTransportFactory.cs
│   └── PskSession.cs              # AES-GCM encryption
└── Extensions/
    └── SecurityExtensions.cs      # UsePskEncryption, UseNoSecurity
```

---

## Sample Implementation

The Shooter game sample demonstrates PSK security:

```
granville/samples/Rpc/
├── Shooter.Shared/GrainInterfaces/
│   └── IPlayerSessionGrain.cs     # Session grain interface
├── Shooter.Silo/
│   ├── Grains/PlayerSessionGrain.cs  # Session implementation
│   └── Controllers/WorldController.cs # HTTP auth endpoint
├── Shooter.ActionServer/
│   └── Program.cs                 # Server PSK configuration
└── Shooter.Client.Common/
    └── GranvilleRpcGameClientService.cs # Client PSK configuration
```

---

## Getting Help

- **Implementation questions**: Start with [PSK-SECURITY-GUIDE.md](PSK-SECURITY-GUIDE.md)
- **Architecture decisions**: See [roadmap/SECURITY-RECAP.md](roadmap/SECURITY-RECAP.md)
- **Threat analysis**: See [THREAT-MODEL.md](THREAT-MODEL.md)
- **Future features**: See [IMPLEMENTATION-GUIDE.md](IMPLEMENTATION-GUIDE.md) (aspirational APIs)

---

## Document History

| Date | Change |
|------|--------|
| 2024-11-30 | Phases 1-3 complete (PSK transport security) |
| 2024-11-30 | Created PSK-SECURITY-GUIDE.md |
| 2024-11-30 | Created this README index |
