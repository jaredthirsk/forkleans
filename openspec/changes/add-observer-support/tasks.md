## 1. Lifecycle contract

- [x] 1.1 Publish the V2-1 non-blocking delete/stop boundary and replace the withdrawn regression
- [x] 1.2 Mark V2-1 resolved-by-decision in validation-2

## 2. Protocol and runtime

- [x] 2.1 Bump the protocol to v4 and carry a response-expectation bit on observer requests
- [x] 2.2 Add a validated server fallback timeout for awaited observer callbacks
- [x] 2.3 Correlate client `RpcResponse` messages with server-initiated observer requests
- [x] 2.4 Dispatch allowed task/value-task observers and propagate response values/exceptions
- [x] 2.5 Honor `InvokeMethodOptions.OneWay` without waiting for a response
- [x] 2.6 Fail pending awaited callbacks promptly on queue rejection, stop, disconnect, and timeout

## 3. Tests and documentation

- [x] 3.1 Cover awaited `Task`, `Task<T>`, client exceptions, `[OneWay] Task`, and `void`
- [x] 3.2 Cover disconnected awaited callback failure and two-client correlation isolation
- [x] 3.3 Update observer and protocol specs/docs; validate the active change strictly
- [x] 3.4 Run the full RPC and Security suites: Security completed 12/12; the unfiltered RPC
  runner emitted discovery only and no completion summary, so it is not reported as a pass
