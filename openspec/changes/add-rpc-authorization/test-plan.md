# RPC Authorization Test Plan

## Overview

This test plan validates the `[Authorize]` attribute and RPC authorization implementation from the `add-rpc-authorization` OpenSpec change.

## Current Status

- **Authorization filter**: Registered via `AddRpcAuthorizationDevelopment()` in ActionServer
- **Default policy**: `AllowAnonymous` (permits all requests without authentication)
- **Logging issue**: Authorization logs are filtered out because `Granville.Rpc.*` is set to Warning level, but successful authorizations log at Debug level

## Prerequisites

1. Shooter sample running via AppHost
2. Log level adjusted to see authorization decisions (see Test 1)

---

## Test 1: Verify Authorization Logging

**Objective**: Confirm the authorization filter is executing and logging decisions.

**Steps**:
1. Modify `Shooter.ActionServer/Program.cs` to add before line 48:
   ```csharp
   builder.Logging.AddFilter("Granville.Rpc.Security", LogLevel.Debug);
   ```
2. Restart the ActionServer
3. Connect a client or bot to the game
4. Check `logs/actionserver-*.log` for `[AUTHZ]` entries

**Expected Result**:
```
[AUTHZ] Allowed IGameGranule.JoinGame for user anonymous (none). Rule: Default: AllowAnonymous
```

**Pass Criteria**: `[AUTHZ]` log entries appear for RPC method calls.

---

## Test 2: Verify Anonymous Access with Default Policy

**Objective**: Confirm anonymous users can access methods when default policy is `AllowAnonymous`.

**Steps**:
1. Ensure `AddRpcAuthorizationDevelopment()` is configured (default)
2. Connect a client without PSK authentication
3. Call game methods (JoinGame, Move, Shoot, etc.)

**Expected Result**: All calls succeed, logged as "Default: AllowAnonymous"

**Pass Criteria**: No authorization failures; game plays normally.

---

## Test 3: Verify `[Authorize]` Attribute Enforcement

**Objective**: Confirm `[Authorize]` attribute requires authentication.

**Steps**:
1. Identify a grain interface with `[Authorize]` attribute
2. Check which interfaces have it:
   ```bash
   grep -r "\[Authorize\]" granville/samples/Rpc/Shooter.Shared/
   ```
3. With an unauthenticated client, call a method on an `[Authorize]` interface
4. Check logs for denial

**Expected Result**:
- If DefaultPolicy is `AllowAnonymous` and method has `[Authorize]`: Request denied
- Log shows: `[AUTHZ] Denied ... Reason: User not authenticated`

**Current Gap**: Need to verify which interfaces actually have `[Authorize]` applied.

---

## Test 4: Verify `[AllowAnonymous]` Override

**Objective**: Confirm `[AllowAnonymous]` on a method overrides interface-level `[Authorize]`.

**Steps**:
1. Find or create a method with `[AllowAnonymous]` on an `[Authorize]` interface
2. Call the method without authentication
3. Verify access is granted

**Expected Result**: Access allowed with rule "[AllowAnonymous]"

---

## Test 5: Verify `[ServerOnly]` Attribute

**Objective**: Confirm `[ServerOnly]` methods reject client calls.

**Steps**:
1. Identify methods with `[ServerOnly]`:
   ```bash
   grep -r "\[ServerOnly\]" granville/samples/Rpc/Shooter.Shared/
   ```
2. Attempt to call a `[ServerOnly]` method from a client
3. Verify rejection

**Expected Result**:
- Client call rejected: "Server-only method"
- Server-to-server call allowed

---

## Test 6: Verify `[RequireRole]` Attribute

**Objective**: Confirm role-based access control works.

**Steps**:
1. Create a test with a user having `UserRole.Guest`
2. Call a method with `[RequireRole(UserRole.User)]`
3. Verify rejection due to insufficient role
4. Upgrade user to `UserRole.User`
5. Verify access granted

**Expected Result**: Role hierarchy enforced (Admin > Server > User > Guest > Anonymous)

---

## Test 7: Verify PSK Authentication Integration

**Objective**: Confirm PSK session keys create authenticated users.

**Steps**:
1. Enable PSK encryption on ActionServer (currently commented out)
2. Connect a client that requests a session key from Silo
3. Verify `[SECURITY] Received PSK session key` log on client
4. Make RPC calls
5. Verify authorization logs show authenticated user with role

**Expected Result**:
- User identity populated from PSK session
- Authorization decisions use the authenticated identity

---

## Test 8: Production Mode Enforcement

**Objective**: Verify `AddRpcAuthorizationProduction()` enforces authentication by default.

**Steps**:
1. Change ActionServer to use `AddRpcAuthorizationProduction()` instead of Development
2. Restart ActionServer
3. Connect unauthenticated client
4. Attempt any RPC call

**Expected Result**: All calls rejected with "User not authenticated" (unless `[AllowAnonymous]`)

---

## Test 9: ClientAccessible Enforcement (Strict Mode)

**Objective**: Verify `EnforceClientAccessibleAttribute` restricts grain access.

**Steps**:
1. Enable strict mode:
   ```csharp
   builder.Services.AddRpcAuthorization(options =>
   {
       options.EnforceClientAccessibleAttribute = true;
   });
   ```
2. Call a grain that does NOT have `[ClientAccessible]` attribute
3. Verify rejection

**Expected Result**: "Grain [GrainName] is not marked as client-accessible"

---

## Test 10: Integration Test with Full Flow

**Objective**: End-to-end test of player authentication and authorization.

**Steps**:
1. Start full Shooter sample with PSK enabled
2. Client connects and gets session key from Silo
3. Client joins game (authenticated)
4. Verify player can access `[Authorize]` methods
5. Verify player cannot access `[ServerOnly]` methods
6. Verify server (ActionServer) can call `[ServerOnly]` methods between zones

**Expected Result**: Full authorization flow works correctly.

---

## Logging Configuration for Testing

Add to `Shooter.ActionServer/Program.cs` before existing logging filters:

```csharp
// Enable authorization decision logging for testing
builder.Logging.AddFilter("Granville.Rpc.Security", LogLevel.Debug);
```

Or set via environment variable:
```bash
export Logging__LogLevel__Granville.Rpc.Security=Debug
```

---

## Test Matrix

| Test | Manual | Automated | Status |
|------|--------|-----------|--------|
| 1. Logging verification | ✓ | - | Pending |
| 2. Anonymous access | ✓ | ✓ | Pending |
| 3. [Authorize] enforcement | ✓ | ✓ | Pending |
| 4. [AllowAnonymous] override | ✓ | ✓ | Pending |
| 5. [ServerOnly] enforcement | ✓ | ✓ | Pending |
| 6. [RequireRole] enforcement | ✓ | ✓ | Pending |
| 7. PSK authentication | ✓ | - | Pending |
| 8. Production mode | ✓ | ✓ | Pending |
| 9. ClientAccessible strict | ✓ | ✓ | Pending |
| 10. Full integration | ✓ | - | Pending |

---

## Known Issues

1. **Logging filtered out**: Default ActionServer config filters `Granville.Rpc.*` to Warning level, hiding Debug-level authorization logs
2. **PSK disabled**: Transport security is disabled in ActionServer (`UseNoSecurity()`)
3. **Task 7.6 incomplete**: Integration testing with actual game flow not yet verified

---

## Files to Check

- Interfaces with authorization attributes:
  - `Shooter.Shared/GrainInterfaces/` - Check for `[Authorize]`, `[ServerOnly]`, `[ClientAccessible]`
  - `Shooter.Shared/RpcInterfaces/` - Check for `[Authorize]`, `[ServerOnly]`

- Authorization implementation:
  - `src/Rpc/Orleans.Rpc.Security/Authorization/DefaultRpcAuthorizationFilter.cs`
  - `src/Rpc/Orleans.Rpc.Server/RpcConnection.cs` (lines 118-137)

- Configuration:
  - `Shooter.ActionServer/Program.cs` (line 328: `AddRpcAuthorizationDevelopment()`)
