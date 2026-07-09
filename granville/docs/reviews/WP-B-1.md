Fix commits: 240101086..e0b853f14

# WP-B validation-1: `[RpcMethod(DeliveryMode)]` wiring (ROADMAP 1.2 / D3)

Fresh-session adversarial review, per the standard validation prompt in
`AI-PROMPTING-PLAN-2026-07.md`. Scope: commits `a8999cf58` (feat: wire `[RpcMethod(DeliveryMode)]`
through to transports) and `2aa53e6ef` (test: cover delivery-mode routing end-to-end), the two most
recent commits on `main` touching the delivery-mode/options-audit paths, identified via
`git log --oneline`.

Build: `dotnet build test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj -c Release` — succeeds,
0 errors, 142 pre-existing warnings (none new).

Baseline test suite: `dotnet test test/Rpc/Orleans.Rpc.Tests -c Release` — **47/47 pass** before any
new tests are added.

With the two adversarial tests added (below): **47 pass, 2 fail** (the two new tests — both fail by
design, demonstrating real defects, not flaky infrastructure).

---

## Findings, ranked by severity

### 1. [HIGH — CONFIRMED] Retry reuses the original request's `MessageId`, causing response misattribution when the original attempt was merely slow, not lost

**Disposition: FIXED** (commit `240101086`). Independently re-verified before fixing: reverted
just this fix, reran `RetryCorrelationTests`, confirmed it fails on the pre-fix code with the
exact symptom described (`SlowPing` returned `"call-1"` after ~651ms instead of `"call-2"`).
Applied the suggested direction (a) variant: `SendRequestAsync` now mints a fresh `Guid` for
`request.MessageId` before every retry attempt (attempt 1 keeps the original). Since the server
already echoes `RpcRequest.MessageId` back as `RpcResponse.RequestId` on every response path
(`RpcConnection.cs` — confirmed via grep, all four `RequestId = request.MessageId` sites), no
wire-format or server change was needed. A late response to an abandoned attempt now fails to
match any `_pendingRequests` entry and is dropped via the existing "unknown request" warning
path, instead of completing a live wait with stale data.

One correction to the test's own timing model was needed to actually exercise the fixed code
path: `RetryProbeGrain`'s original fixed 600ms-per-call delay meant *every* attempt would
structurally exceed the 300ms per-attempt timeout, so after the fix both attempt 1 and attempt 2
would honestly time out — the test could never observe a legitimate "call-2" success, fix or no
fix. Changed the grain so only the *first* physical call is slow (600ms) and later calls answer
in 250ms, preserving the original race window (attempt 1's stale response arrives at ~600ms,
after attempt 2 registers at ~400ms and before attempt 2's own response at ~650ms or its ~700ms
timeout) while making the corrected behavior actually reachable. Re-verified the updated test
still fails pre-fix and passes post-fix.

**Where:** `src/Rpc/Orleans.Rpc.Client/OutsideRpcClient.cs`, `SendRequestAsync`/`SendRequestAttemptAsync`
(lines 666–766), correlated against `HandleResponse` (lines 575–590).

**The bug:** `SendRequestAsync` retries by calling `SendRequestAttemptAsync` again with the *same*
`Protocol.RpcRequest` object built once in `InvokeAsync` — same `MessageId` on every attempt. Each
attempt registers a **new** `TaskCompletionSource` in `_pendingRequests` keyed by that `MessageId`
(`TryAdd` at line 706). Responses are matched purely by `MessageId` in `HandleResponse`
(`_pendingRequests.TryRemove(response.RequestId, out var tcs)`).

If attempt 1 times out client-side (its wait window elapses) but the server is still processing it —
the request was never lost, just slow — the client removes attempt 1's pending-request entry and
retries. If attempt 1's real response then arrives *after* attempt 2 has re-registered under the same
`MessageId` but *before* attempt 2's own response arrives, `HandleResponse` matches attempt 1's stale
response to attempt 2's `TaskCompletionSource`. The caller of the retried call silently receives
attempt 1's response — not attempt 2's — with no error, no log visible to the caller, nothing to
indicate anything went wrong. When attempt 2's real response later arrives, `TryRemove` fails (already
consumed) and it is silently dropped with only a `LogWarning("Received response for unknown request")`.

The implementer's own doc comment on `SendRequestAsync` only discloses "*a grain method... may be
invoked more than once*" (an at-least-once side-effect risk). The actual failure mode is worse: the
**caller can receive a response value that does not correspond to the call it thinks it made** — for
a non-idempotent or state-dependent method, this is silent data corruption, not just a duplicate
side effect. This is squarely in-scope for WP-B: retries didn't exist before this commit; this is a
new bug introduced by wiring `MaxRetryAttempts`/`RetryDelayMs`.

**Reproduced with a new failing test:** `test/Rpc/Orleans.Rpc.Tests/RetryCorrelationTests.cs` —
`Retry_Delivers_The_Retried_Attempts_Own_Response_Not_A_Stale_Earlier_Ones`. A grain method
(`IRetryProbeGrain.SlowPing`, added in `test/Rpc/Orleans.Rpc.TestGrain{Interfaces,s}`) sleeps a fixed
600ms per physical call and labels its response with the physical call number. With
`RequestTimeoutMs=300`, `MaxRetryAttempts=1`, `RetryDelayMs=100`: attempt 1 sent at t=0, times out at
t=300, attempt 2 sent at t=400; attempt 1's real response arrives ~t=600 (after attempt 2's
registration, before attempt 2's own response at ~t=1000 or its own timeout at ~t=700). Expected
`"call-2"`; actual observed **`"call-1"`**, returned after ~650ms — well before the retry's own
response could possibly have arrived. Confirms the race is real and easily triggered, not a
theoretical corner case.

**Suggested direction (not implemented — out of scope per instructions):** mint a fresh correlation
ID per physical attempt (not per logical call), and either (a) have the server echo back the
attempt's ID so late responses to abandoned attempts are recognizable and dropped rather than merged
into a live wait, or (b) track "abandoned" MessageIds explicitly and ignore responses that arrive for
them instead of trusting whatever `TaskCompletionSource` currently occupies that dictionary slot.

---

### 2. [MEDIUM — CONFIRMED] `RpcMethodAttribute`'s own default (`Reliable`) silently disagrees with `RpcDeliveryModeResolver`'s no-attribute default (`ReliableOrdered`)

**Disposition: FIXED** (commit `75e64f866`). Independently re-verified: the test added during
the validation pass (`Method_Attributed_Without_Explicit_DeliveryMode_Also_Defaults_To_
ReliableOrdered`) was already in the working tree, uncommitted, and already failing
(`Reliable` observed vs. `ReliableOrdered` expected) prior to this fix session touching
anything. Took the first suggested direction: changed `RpcMethodAttribute.DeliveryMode`'s
property-initializer default from `RpcDeliveryMode.Reliable` to `RpcDeliveryMode.ReliableOrdered`,
aligning it with `RpcDeliveryModeResolver`'s no-attribute fallback so "attribute absent" and
"attribute present but `DeliveryMode` unset" produce the same result. Verified via grep that
every existing `[RpcMethod(...)]` use site (`granville/samples/`, `test/Rpc/`) sets
`DeliveryMode` explicitly, so this change only affects the previously-inconsistent implicit
default, not any current call site's resolved behavior.

**Where:** `src/Rpc/Orleans.Rpc.Sdk/RpcMethodAttribute.cs` line 14
(`DeliveryMode { get; set; } = RpcDeliveryMode.Reliable`) vs.
`src/Rpc/Orleans.Rpc.Abstractions/RpcDeliveryModeResolver.cs` line 226
(`attribute?.DeliveryMode ?? RpcDeliveryMode.ReliableOrdered`).

**The bug:** The commit's stated policy (D3 fix direction, restated in the resolver's own doc comment)
is "unattributed methods default to ReliableOrdered." But that fallback only fires when
`GetCustomAttribute<RpcMethodAttribute>()` returns `null` — i.e., the attribute is *completely absent*.
A method decorated with `[RpcMethod(...)]` for an unrelated reason — e.g. `MaxMessageSize = ...`, or
(more realistically) `SupportsAsyncEnumerable = true`, which is a real, documented, currently-unwired-
but-presumably-someday-wired flag on the very same attribute — without explicitly setting
`DeliveryMode`, silently gets `RpcDeliveryMode.Reliable` (unordered) from the attribute's own property
initializer, not `ReliableOrdered`. A developer who has made *no more of an explicit delivery-mode
choice* than someone who left the attribute off entirely gets a *different, weaker* ordering guarantee
with zero signal that anything changed. For ordering-sensitive game state updates, adding an unrelated
`[RpcMethod]` property is a silent ordering downgrade.

This gap predates this commit (the attribute already had this default before D3), but this commit is
what makes the default *consequential* — before, delivery mode was decorative and this discrepancy was
inert. The options audit in the commit message doesn't surface it.

**Reproduced with a new failing test:**
`test/Rpc/Orleans.Rpc.Tests/DeliveryModeRoutingTests.cs` —
`Method_Attributed_Without_Explicit_DeliveryMode_Also_Defaults_To_ReliableOrdered`, using a new
`IDeliveryModeTestGrain.PartiallyAttributedPing()` method attributed only with
`[RpcMethod(MaxMessageSize = 32768)]`. Expected `ReliableOrdered`; actual observed **`Reliable`**.

**Suggested direction (not implemented):** either change `RpcMethodAttribute.DeliveryMode`'s default
to `ReliableOrdered` (aligning the attribute with the resolver's documented policy), or have the
resolver detect "attribute present but `DeliveryMode` not explicitly set" (e.g. via a nullable backing
field) rather than relying on the attribute's own property initializer.

---

### 3. [LOW — PLAUSIBLE, not test-verified] Error/authorization-denial responses inherit the failed method's delivery mode instead of always using ReliableOrdered

**Disposition: FIXED, upgraded to CONFIRMED** (commit `e0b853f14`). Per the fix-loop tiebreaker
rule, wrote the failing test the original validator judged infeasible ("the failure requires
deliberately dropping a specific packet on an unreliable channel, which the two transports...
don't expose a hook for") — but the finding doesn't actually require dropping a packet, only
observing which delivery mode a control-plane response used. New
`AuthorizationDenialDeliveryModeTests` wraps the *server's* transport factory with the existing
`RecordingRpcTransportFactory` hook (previously client-only) and adds a test-only
`IRpcAuthorizationFilter` that unconditionally denies one specific method name. Ran it against
the pre-fix code first: observed `Unreliable` where `ReliableOrdered` was expected, confirming
the finding exactly as described (`test/Rpc/Orleans.Rpc.Tests/AuthorizationDenialDeliveryModeTests.cs:129`).
Fixed both flagged sites in `RpcConnection.ProcessRequestAsync` — the authorization-denial
response and the outer-catch exception response — to hard-code `RpcDeliveryMode.ReliableOrdered`
instead of reusing the resolved `deliveryMode` local; the success-path response still uses the
resolved mode. Re-ran the new test post-fix: passes.

**Where:** `src/Rpc/Orleans.Rpc.Server/RpcConnection.cs`, `ProcessRequestAsync` (lines ~112–199). The
`deliveryMode` local is resolved once from the invokable's method metadata right after deserialization
succeeds, then reused for *every* response path off that request: the success path, the authorization-
denial path, and the exception path.

**The concern:** if a method is attributed `Unreliable`, an authorization denial or an unhandled
exception for that method is sent back to the client over the unreliable channel. If that packet is
lost (which is the entire point of choosing `Unreliable`), the client doesn't learn about the
denial/exception — it just times out, and (per finding #1's mechanism) may retry into the same denial
repeatedly rather than failing fast with the actual reason. Control-plane information (the request
categorically failed, as opposed to "the normal successful response for this delivery-mode-appropriate
method") arguably warrants `ReliableOrdered` regardless of the invoked method's own delivery mode.

Not backed by a new test — the failure requires deliberately dropping a specific packet on an
unreliable channel, which the two transports used in `test/Rpc` don't expose a hook for. Flagging as
lower-confidence/PLAUSIBLE rather than CONFIRMED; worth a look but not asserted as broken.

---

## Missing test coverage

**Disposition: DEFERRED (out of scope for this fix pass).** These are requests for new test
coverage of already-shipped, already-disclosed behavior from `a8999cf58`, not defects — nothing
here reproduces as a failing test against current code. Fixing findings #1-#3 above did not
change any of these paths. Tracked as follow-up work rather than fixed here to keep this pass
scoped to the three findings; not yet filed as separate ROADMAP/issue entries.

None of the following newly-wired behaviors from `a8999cf58` have any test in `test/Rpc/` (confirmed
via `grep -rl "MaxPacketSize\|ConnectionTimeoutMs\|ReliableRetryCount\|ReliableRetryTimeoutMs" test/Rpc/`
— zero hits before this review):

- `RpcTransportOptions.MaxPacketSize` outbound-guard enforcement (LiteNetLib and Ruffles both throw
  `InvalidOperationException` on oversized sends — untested on both).
- `RpcClientOptions.ConnectionTimeoutMs` actually bounding `ConnectToServerAsync` (the commit message
  cites a real prior bug — `CrossZoneRpcService` setting this and getting no effect — with no
  regression test guarding the fix).
- `RpcTransportOptions.ReliableRetryCount`/`ReliableRetryTimeoutMs` actually reaching Ruffles'
  `SocketConfig` (this review only confirmed via static grep that the fields are read, not that the
  Ruffles socket honors them at runtime).
- The `MaxRetryAttempts=0` case (retries disabled) — untested; also untested that a *non-timeout*
  failure (e.g. a deserialization or authorization failure) does *not* get retried, as the doc comment
  claims.

## Grep-gate: every property on `RpcTransportOptions`, `RpcClientOptions`, `RpcServerOptions`,
`RpcMethodAttribute` has a reader

Verified individually via `grep -rn "\.$prop\b"` across `src/Rpc/` and `granville/samples/Rpc/` for
every remaining property on the four options/attribute classes:

- `RpcTransportOptions`: `TransportType`, `MaxPacketSize`, `ReliableRetryCount`,
  `ReliableRetryTimeoutMs` — all have readers (confirmed above/in commit diff).
- `RpcClientOptions`: `ClientId`, `ConnectionTimeoutMs`, `RequestTimeoutMs`, `MaxRetryAttempts`,
  `RetryDelayMs`, `ServerEndpoints` — all have readers in `OutsideRpcClient.cs`.
- `RpcServerOptions.MaxConnections`/`ConnectionTimeoutMs`: confirmed **still unwired** — zero readers
  anywhere in `src/Rpc/`. This matches the commit message's own disclosure ("Not touched (flagged, not
  silently dropped)"), so it is not a new finding — just confirming the disclosure is accurate.
- `RpcMethodAttribute.MaxMessageSize`/`EnableCompression`/`SupportsAsyncEnumerable`: confirmed **still
  unwired** — the only files referencing them are the attribute's own declaration and
  `RpcDeliveryModeResolver.cs`'s doc comment. Also matches the commit's own disclosure.
- `RpcConnectionAttribute`: confirmed fully deleted, and its one call site
  (`IHelloGrain`'s `[RpcConnection(PersistentConnection = true)]`) was removed in `2aa53e6ef` rather
  than left dangling. No remaining references anywhere in the tree.

No previously-undisclosed dead options were found. The audit in the commit message is accurate as far
as it goes — the gap is in the *interaction* between wired options (finding #1: retry + correlation)
and between a wired option and an unwired-but-attribute-adjacent default (finding #2), not in an
undisclosed dead property.

---

## Files touched by this review (test-only; no production code changed)

- `test/Rpc/Orleans.Rpc.Tests/RetryCorrelationTests.cs` (new) — finding #1.
- `test/Rpc/Orleans.Rpc.TestGrainInterfaces/IRetryProbeGrain.cs` (new),
  `test/Rpc/Orleans.Rpc.TestGrains/RetryProbeGrain.cs` (new) — grain used by finding #1's test.
- `test/Rpc/Orleans.Rpc.Tests/DeliveryModeRoutingTests.cs` (modified — added one `[Fact]`) — finding #2.
- `test/Rpc/Orleans.Rpc.TestGrainInterfaces/IDeliveryModeTestGrain.cs`,
  `test/Rpc/Orleans.Rpc.TestGrains/DeliveryModeTestGrain.cs` (modified — added
  `PartiallyAttributedPing()`) — grain method used by finding #2's test.

No production code under `src/Rpc/` was modified. Per instructions, findings are reported, not fixed.
