# Change: Make RPC and Orleans DI coexistence order-independent

## Why

RPC currently installs fallback unkeyed Orleans service registrations as part of normal setup.
When an application also configures Orleans, the registration order determines which runtime owns
shared interfaces such as `IGrainFactory` and `IClusterManifestProvider`.

## What Changes

- Make normal RPC client and server setup register conflicting Orleans interfaces only with the
  `"rpc"` key.
- Add explicit client and server standalone setup APIs that opt in to unkeyed compatibility aliases.
- Add typed service-provider accessors for the RPC client and keyed RPC services.
- Fail at startup when standalone aliases share a container with conflicting Orleans registrations.
- Move Shooter and RPC tests to the explicit standalone or typed-accessor APIs.

## Impact

- Affected capability: `rpc-di-coexistence`.
- Affected code: RPC client/server hosting defaults, activation service resolution, Shooter setup,
  and RPC test hosts.
- **BREAKING:** applications which resolve RPC through unkeyed Orleans interfaces must opt in to
  standalone mode or use the new typed accessors.
