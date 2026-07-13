# Change: Complete observer lifecycle and add two-way RPC observer methods

## Why

The first observer implementation intentionally supported only `void` callbacks. That differs
from Orleans, whose observer interfaces can use `Task`, `Task<T>`, `ValueTask`, and
`ValueTask<T>`. RPC grains therefore cannot await a client observer result or receive a client
exception, and the previous lifecycle text overstated what non-blocking delete/stop can guarantee.

## What Changes

- Publish the Orleans-compatible non-blocking deletion/stop boundary: the route is unregistered
  and no new callback is admitted or dequeued after delete/stop returns; a dequeued callback can
  still finish application code.
- Permit `void`, `Task`, `Task<T>`, `ValueTask`, and `ValueTask<T>` observer methods.
  `void` remains one-way; `[OneWay]` makes task-returning observer methods fire-and-forget.
- Add correlated client-to-server callback responses over the existing duplex connection. Reuse
  `RpcResponse` and the observer request `MessageId`; results and exception `Response` values
  return to the awaiting grain.
- Bound awaited callbacks using their Orleans default response timeout when present and a validated
  RPC server fallback. Disconnect, target rejection, and timeout fault the awaiting grain clearly.
- Bump the wire protocol from v3 to v4 because observer request framing gains the response
  expectation used for reverse correlation.

## Impact

- Affected specs: `rpc-observers`, `rpc-contract-validation`.
- Affected code: RPC protocol messages, client observer directory/receive path, server connection
  correlation and observer reference runtime, server options, and RPC observer integration tests.
- No upstream Orleans files are modified. The existing keyed `"rpc"` DI boundary remains the sole
  binding path for RPC observer references in co-hosted processes.
