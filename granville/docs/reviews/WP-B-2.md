Fix commits: a78ae3da1..da25eb628

# WP-B validation-2: verification of the WP-B-1 fix pass (ROADMAP 1.2 / D3)

Fresh-session adversarial re-review. Scope: the three fix commits named in `WP-B-1.md`'s
`Fix commits:` marker — `240101086` (retry MessageId), `75e64f866` (attribute default),
`e0b853f14` (control-plane delivery mode) — plus `772d06181` (dispositions doc), verified
against the pre-fix baseline `2aa53e6ef`.

Environment: Linux, .NET SDK 10.0.204, `DOTNET_ROLL_FORWARD=Major` for the net8.0 test host.

Build: `dotnet build test/Rpc/Orleans.Rpc.Tests -c Release` — succeeds, 0 errors, no new warnings.
Full suite at `HEAD`: **50/50 pass**, 9s.

**Bottom line.** All three dispositions verify. Every "FIXED" claim is backed by a test that fails
on the pre-fix code with exactly the symptom described, and each test is guarded by *its own* fix
and no other (verified by isolated single-file reverts). No regressions were introduced. The
"DEFERRED" disposition does **not** verify: the items are not tracked anywhere. My own adversarial
pass surfaced one substantive new finding (the retry feature is on by default with a blast radius
nobody has disclosed) and one real fragility in the new retry test, plus doc rot.

---

## Part 1 — Verifying the claimed dispositions

### Method

For each fix I reverted **only that fix's production file** to `2aa53e6ef`, leaving the tests and
the other two fixes at `HEAD`, and re-ran the three tests. This distinguishes "the test reproduces
the bug" from "the test happens to be green because of some other change in the same range."

```
git checkout 2aa53e6ef -- <one production file>
dotnet test --filter "RetryCorrelationTests|AuthorizationDenialDeliveryModeTests|Method_Attributed_Without_Explicit_DeliveryMode"
```

### Results — a clean 1:1 mapping

| Reverted production file | Test that fails | Observed symptom |
|---|---|---|
| `Orleans.Rpc.Client/OutsideRpcClient.cs` | `RetryCorrelationTests.Retry_Delivers_The_Retried_Attempts_Own_Response_Not_A_Stale_Earlier_Ones` | `Expected "call-2", Actual "call-1"` — returned after 676ms |
| `Orleans.Rpc.Sdk/RpcMethodAttribute.cs` | `DeliveryModeRoutingTests.Method_Attributed_Without_Explicit_DeliveryMode_Also_Defaults_To_ReliableOrdered` | `Expected ReliableOrdered, Actual Reliable` |
| `Orleans.Rpc.Server/RpcConnection.cs` | `AuthorizationDenialDeliveryModeTests.Authorization_Denial_For_Unreliable_Method_Still_Uses_ReliableOrdered` | `Expected ReliableOrdered, Actual Unreliable` |

In each of the three isolated runs, exactly 1 of 3 tests failed and the other 2 passed. Reverting
all three production files at once fails all three. No test is cross-guarded.

### Finding #1 (HIGH, retry MessageId reuse) — **disposition VERIFIED**

The fix (`OutsideRpcClient.SendRequestAsync`, mint a fresh `Guid` into `request.MessageId` when
`attempt > 1`) is correct and minimal. I checked the things that could make an in-place mutation of
a shared object unsafe, and none apply:

- `Protocol.RpcRequest` is constructed fresh per logical call in `InvokeAsync`
  (`OutsideRpcClient.cs:918`) and is not cached, pooled, or shared across concurrent calls.
- `SendRequestAttemptAsync` re-serializes the request on every attempt (line 727), so the new
  `MessageId` genuinely reaches the wire — it isn't shadowed by a payload serialized once.
- The mutation happens at the *top* of the next loop iteration, after the previous attempt's
  `_pendingRequests.TryRemove(request.MessageId)` in the `OperationCanceledException` handler
  (line 755). No orphaned dictionary entry, no leak.
- The `TryAdd` "Duplicate request ID" guard (line 716) is unaffected.
- The retry-warning log at line 688 still logs the *failed* attempt's id, which is the useful one.
- The server echoes `RpcRequest.MessageId` into `RpcResponse.RequestId` on every response path
  (`RpcConnection.cs:133, 180, 197, 284, 377`; `RpcServer.cs:427`) — re-confirmed by grep, so no
  wire-format or server change was needed, as the disposition claims.

The reviewer's correction to the test's timing model is also sound and honestly described: with the
original fixed 600ms-per-call grain delay, both attempts would structurally exceed the 300ms
per-attempt timeout and the fixed client would time out honestly, never reaching `"call-2"`. See
Finding N2 below, though — the corrected model has a fragility the disposition doesn't mention.

### Finding #2 (MEDIUM, attribute default) — **disposition VERIFIED**

`RpcMethodAttribute.DeliveryMode`'s initializer changed `Reliable` → `ReliableOrdered`, aligning it
with `RpcDeliveryModeResolver.Resolve`'s `attribute?.DeliveryMode ?? RpcDeliveryMode.ReliableOrdered`
fallback (`RpcDeliveryModeResolver.cs:21-22`). I re-ran the grep the disposition cites: every
`[RpcMethod(...)]` use site in `granville/samples/` and `test/Rpc/` sets `DeliveryMode` explicitly
except the deliberately-partial `PartiallyAttributedPing()` probe, so nothing else changes behavior.

One process note: this silently changes a **public API default in a shipped assembly**
(`Granville.Rpc.Sdk`). A downstream consumer who wrote `[RpcMethod(MaxMessageSize = ...)]` and
relied on the implicit `Reliable` now gets `ReliableOrdered`. The change is a strengthening
(ordering added, never removed), so the risk is low, but `a8999cf58` was marked `feat(rpc)!` while
`75e64f866` is an unmarked `fix(rpc)`. Worth a changelog line.

### Finding #3 (LOW→CONFIRMED, control-plane delivery mode) — **disposition VERIFIED**

The claim that the original validator's "needs packet-drop simulation" reasoning was wrong holds up:
observing *which delivery mode was passed to the transport* is sufficient, and
`RecordingRpcTransportFactory` (already present in `DeliveryModeRoutingTests.cs:75`, wrapping both
`SendAsync` and `SendToConnectionAsync`) can be registered on the server side. The new test is not
tautological — it drives a real end-to-end LiteNetLib call, asserts the caller sees
`InvalidOperationException("Authorization denied: ...")`, and independently asserts the recorded
server-side send mode. It fails pre-fix with `Actual: Unreliable`.

The fix hard-codes `RpcDeliveryMode.ReliableOrdered` at both flagged sites
(`RpcConnection.cs:143` authorization denial, `:202` outer-catch exception) and leaves the success
path on the resolved mode (`:185`). I checked the remaining server response paths for the same
class of bug and they were already correct: `SendResponseAsync`'s default parameter is
`ReliableOrdered` (`RpcConnection.cs:237`), which covers the async-enumerable start ack (`:380`)
and `RpcServer`'s handshake-refusal response (`RpcServer.cs:427`).

One scope clarification the commit message overstates. It says exception responses now go
ReliableOrdered — but a **grain-thrown exception** is not routed through the outer catch. It is
caught at `RpcConnection.cs:163-166`, wrapped via `Response.FromException(ex)`, and sent on the
*success* path as `Success = true` with the method's own delivery mode (`:185`). So a grain that
throws on an `[RpcMethod(Unreliable)]` method still has its exception ride the lossy channel. I
consider this correct-by-design — it is the method's normal response, and `Unreliable` means the
caller accepted response loss — but the commit message's "unhandled-exception responses now always
use ReliableOrdered" reads broader than what shipped. Only *transport-level* failures
(deserialization, activation, payload serialization) hit the fixed path.

### Grep-gate — **re-verified, and extended**

I re-ran the audit independently and it holds:

- `RpcServerOptions.MaxConnections` / `ConnectionTimeoutMs`: still zero readers in `src/Rpc/`.
  Matches the disclosure.
- `RpcMethodAttribute.MaxMessageSize` / `EnableCompression` / `SupportsAsyncEnumerable`: still
  unwired. Matches the disclosure.
- **Extended:** D3's text also names `MaxConcurrentRequests` and the global
  `RpcTransportOptions.EnableReliableDelivery` boolean. Both are now **entirely absent** from
  `src/` and `granville/samples/` — deleted, not merely unread. WP-B-1 didn't check these two by
  name; they check out.

### "Missing test coverage" — **disposition DEFERRED does NOT verify**

The prompt's criterion is that deferred items be *actually tracked*. They are not. `WP-B-1.md`
itself concedes: *"not yet filed as separate ROADMAP/issue entries."* I searched
`granville/docs/` and `openspec/` for tracking of `MaxPacketSize`, `ConnectionTimeoutMs`,
`ReliableRetryCount`/`ReliableRetryTimeoutMs`, and the `MaxRetryAttempts=0` case; the only hits are
`CRITICAL-REVIEW-2026-07.md` (which describes D3 generally, not these coverage gaps), the two
`AI-PROMPT*` files (which contain the *original WP-B assignment*, not follow-up work), and
`WP-B-1.md` itself. **A deferral recorded only in the review document that deferred it is not
tracking.** These four gaps will be lost. Recommend a ROADMAP entry or an OpenSpec change before
WP-B is closed.

I agree with the substance of the deferral, though: none of the four reproduce as a failing test
against current code, and the fixes didn't touch those paths. It's a filing problem, not a
correctness problem.

---

## Part 2 — Regression check on the fixes themselves

No regressions found. Full suite 50/50 at `HEAD`; the three isolated reverts show no collateral
failures; no production behavior outside the three intended sites changed. Specifically checked and
cleared: `_pendingRequests` lifecycle across retries, telemetry pairing of
`RecordPendingRequest(true/false)`, the `GetConnectionForRequest` path (keys on `GrainId` /
`TargetZoneId`, not `MessageId`), and `RpcSecurityContext`/`RpcAuthorizationContext.RequestId`
(both read `request.MessageId` server-side, after the wire hop, so they see the attempt's id — which
is the correct one).

---

## Part 3 — My own adversarial pass against D3

Treating D3 as a first review. D3's mandate has two halves: *"map the attribute to transport
channels, default unattributed to ReliableOrdered"* and *"audit every options property: wire it or
delete it. Dead configuration is worse than no configuration."*

### N1. [HIGH — CONFIRMED] Wiring `MaxRetryAttempts` silently turned on 4× invocation and 4× failure latency for every existing consumer, by default

**Where:** `src/Rpc/Orleans.Rpc.Abstractions/Configuration/RpcClientOptions.cs:30,35` —
`MaxRetryAttempts = 3`, `RetryDelayMs = 1000`, `RequestTimeoutMs = 30000`; consumed at
`OutsideRpcClient.cs:668` (`var maxAttempts = 1 + Math.Max(0, _clientOptions.MaxRetryAttempts)`).

**The bug.** Before `a8999cf58`, `MaxRetryAttempts` was dead configuration — I confirmed with
`git grep MaxRetryAttempts a8999cf58^ -- src/Rpc` that its only occurrences were the property
declaration and a code sample inside `docs/MULTI-SERVER-IMPLEMENTATION.md`. Nothing read it. D3
correctly identified it as defined-but-unenforced and said to wire it or delete it. `a8999cf58`
wired it — **and kept the default of 3.**

The consequence was never disclosed. Every existing Granville RPC consumer, with no configuration
change at all, went from:

- **at-most-once** dispatch and a `TimeoutException` after `RequestTimeoutMs` (30s default), to
- **up to four physical grain invocations** per logical call, and a `TimeoutException` only after
  `4 × 30 000ms + 3 × 1 000ms ≈ 123 seconds`.

This is not theoretical. I reproduced it with a temporary test that changed *only*
`RequestTimeoutMs` (to 150ms) and left `MaxRetryAttempts`/`RetryDelayMs` at their shipped defaults,
against a grain that counts its physical invocations:

```
caller observed TimeoutException after 3620ms
  (RequestTimeoutMs=150, defaults MaxRetryAttempts=3 / RetryDelayMs=1000)
grain was physically invoked 4 times for one logical call
```

Both assertions (`elapsed > 3000ms`, `callCount == 4`) passed. Scaled to the shipped 30s timeout
this is the 123-second figure above.

Two distinct harms:

1. **Silent at-least-once for non-idempotent methods.** `SendRequestAsync`'s doc comment discloses
   this in passing (*"a grain method... may be invoked more than once"*), but a doc comment on an
   internal method is not a migration note, and the default being `3` rather than `0` means users
   opt *out*, not in. For a game server this is exactly the wrong polarity: a dropped
   `[RpcMethod(Unreliable)]` position update should be forgotten, not replayed 1s later.
2. **Failure latency.** A dead server now takes ~2 minutes to surface as a timeout instead of 30
   seconds. `RetryDelayMs = 1000` on a UDP game transport is itself a strange default — a full
   second between attempts, when the whole point of the transport is sub-100ms round trips.

Note this is *orthogonal* to WP-B-1 finding #1: `240101086` stopped the retry from returning
*corrupt* data, but did nothing to the blast radius. It arguably makes the default more visible
(each abandoned attempt now emits a `LogWarning("Received response for unknown request")`), which
is an improvement, but a warning per retry on a busy client is its own noise problem.

**Suggested direction:** default `MaxRetryAttempts = 0` (retries opt-in), drop `RetryDelayMs` to
something transport-appropriate, and never retry a method whose resolved delivery mode is
`Unreliable` — retrying on the lossy channel contradicts the mode's contract. Whatever is chosen,
the default change deserves a `!` breaking-change marker and a release note. Neither `a8999cf58`'s
option audit nor `WP-B-1.md` surfaced this.

**Disposition: FIXED** (commit `a78ae3da1`, marked `!` as a breaking change). `MaxRetryAttempts`
now defaults to `0`, so retries are opt-in and the shipped default restores at-most-once dispatch
and a single-`RequestTimeoutMs` failure latency. `SendRequestAsync` short-circuits `maxAttempts` to
1 when the resolved delivery mode is `Unreliable` (`OutsideRpcClient.cs:672`), so an
`[RpcMethod(Unreliable)]` method is never replayed regardless of configuration. Covered by
`RetryPolicyTests`. The suggestion to lower `RetryDelayMs` was **not** taken: with retries now
opt-in, a consumer who sets `MaxRetryAttempts > 0` is choosing the retry semantics deliberately,
and 1000ms remains a defensible starting point for them to tune; changing it would alter behavior
for that opt-in caller without evidence about what value is right. Left at 1000ms with the
XML comment documenting that it only applies when `MaxRetryAttempts` is above 0.

### N2. [MEDIUM] `RetryCorrelationTests` silently depends on a known defect (D5) and will fail — looking like a retry regression — the moment that defect is fixed

**Where:** `test/Rpc/Orleans.Rpc.Tests/RetryCorrelationTests.cs` +
`test/Rpc/Orleans.Rpc.TestGrains/RetryProbeGrain.cs`.

The corrected timing model requires attempt 2 (dispatched at ~t=400ms) to **execute concurrently**
with attempt 1's still-running invocation (t=0→600ms), so that attempt 2's 250ms call answers at
~t=650ms, inside its own 400→700ms window. That only works because Granville RPC's server invokes
grains directly — `RpcConnection.ProcessRequestAsync` does `invokable.SetTarget(grainContext);
await invokable.Invoke()` (`:154-161`), never scheduling onto an activation message loop
(`SimpleRpcGrainContext.Scheduler` throws `NotSupportedException`). I confirmed the overlap
empirically: the test returns `"call-2"` at ~660ms, which is only reachable if call 2 started
before call 1 finished.

That concurrency is precisely the defect `CRITICAL-REVIEW-2026-07.md` **D5** records as *"Wrongly
absent: single-threaded turn-based execution — requests dispatch concurrently onto the same grain
instance with no gate,"* with the stated fix being a per-activation work-item queue. When D5 lands,
attempt 2 will queue behind attempt 1, start at t=600ms, answer at t=850ms — past its own 700ms
deadline. `RetryCorrelationTests` will then fail with a `TimeoutException`, and the failure will
look like a regression in `240101086` rather than a stale test.

Secondary: even today the margin is thin. Attempt 2's response lands at ~650ms against a 700ms
deadline — a ~40–50ms budget on a machine under load. Five consecutive local runs passed at
773–785ms wall-clock, so it is not flaky *here*, but the design leaves little headroom for CI.

**Suggested direction:** make the probe independent of grain-concurrency semantics — e.g. mark
`RetryProbeGrain` explicitly reentrant (documenting the dependency), or restructure so the slow
first call and the fast retry do not need to overlap on one activation, or widen the retry's timeout
so the margin isn't ~7%.

**Disposition: DEFERRED, and tracked** (commit `da25eb628`). Tracked in `granville/ROADMAP.md` row
**1.2b**, which names the rework explicitly and ties it to 1.5's per-activation gate. The test's own
doc comment (`RetryCorrelationTests.cs:26-36`) now carries the D5 dependency, so whoever lands 1.5
and sees the `TimeoutException` is told, at the failure site, that this is a stale test rather than
a regression in `240101086`. Not restructured now, on purpose: the correct restructuring depends on
what 1.5 chooses for the opt-out-reentrancy attribute, which does not exist yet. The thin ~40–50ms
CI margin is accepted for the interval — five consecutive local runs passed at 773–785ms.

### N3. [LOW] The server-side half of D3 is correct but has no permanent test

D3's central claim is that both sides map the attribute to a transport channel. `test/Rpc` asserts
this only for **client** sends (`DeliveryModeRoutingTests`), and after `e0b853f14` asserts exactly
one **server** send — the authorization *denial*, which is now hard-coded and therefore no longer
exercises the resolver at all. Nothing asserts that a server's *success* response for
`[RpcMethod(Unreliable)]` actually goes out `Unreliable`.

I wrote a temporary test that does (server-side `RecordingRpcTransportFactory`, no auth filter,
calling `UnreliablePing()` then `ReliableOrderedPing()`), and it **passes** — the server response
really does use the method's own mode in both cases. So this is a coverage gap, not a bug. Worth
about ten lines to make permanent, and it directly guards the half of D3 that regressing would be
hardest to notice (a silent downgrade of every response to `ReliableOrdered` would break nothing
functionally, only performance).

**Disposition: FIXED** (commit `5540002e8`). The probe was made permanent as
`test/Rpc/Orleans.Rpc.Tests/ServerResponseDeliveryModeTests.cs`, asserting that a server's *success*
response for `[RpcMethod(Unreliable)]` goes out `Unreliable` and that a `ReliableOrdered` method's
does not. This closes the server-side half of D3 against silent downgrade.

### N4. [LOW] Doc rot introduced by the fixes, at exactly the two places a reader looks

- `OutsideRpcClient.cs:662` — `SendRequestAsync`'s XML comment still reads *"a retry re-sends the
  request verbatim."* After `240101086` it does not: the `MessageId` is remade. This is the one
  sentence a reader consults to learn the correlation semantics, and it now contradicts the code
  ten lines below it.
- `RpcConnection.cs:111-115` — the comment *"Transport-level failures (payload deserialization,
  authorization denial) have no resolved method to derive a delivery mode from; they default to
  ReliableOrdered"* describes a mechanism that `e0b853f14` removed. Both failure paths now
  hard-code `ReliableOrdered`, so the `= RpcDeliveryMode.ReliableOrdered` initializer on line 115 is
  dead (always overwritten at 119 before its only surviving use at 185), and the comment points at
  a variable that no longer serves the purpose described.
- `test/Rpc/Orleans.Rpc.TestGrainInterfaces/IDeliveryModeTestGrain.cs:22-25` — the comment on
  `PartiallyAttributedPing()` still asserts the pre-fix behavior in the present tense (*"silently
  differs because ... property initializer (RpcDeliveryMode.Reliable)"*). That initializer is now
  `ReliableOrdered`.

**Disposition: FIXED** (commits `a78ae3da1`, `da25eb628`). All three sites corrected.
`SendRequestAsync`'s XML comment no longer claims a retry re-sends the request verbatim; it now
states that each attempt carries a fresh `MessageId`, and documents the retry-policy defaults
introduced by N1's fix. `RpcConnection`'s delivery-mode local is declared where it is resolved and
its comment no longer describes failure paths as deriving from it (they hard-code `ReliableOrdered`),
which also removes the dead initializer. `IDeliveryModeTestGrain`'s probe comment no longer asserts
the fixed bug in the present tense.

### N5. [LOW — pre-existing, not a regression] The outer catch can emit a second response for the same request

If the success-path `SendResponseAsync(response, deliveryMode)` (`RpcConnection.cs:185`) throws —
reachable via the LiteNetLib/Ruffles `MaxPacketSize` outbound guard that `a8999cf58` added, which
throws `InvalidOperationException` on an oversized send — control falls into the outer catch, which
constructs a *second* `RpcResponse` with the same `RequestId` and sends it (`:195-202`). The client's
`HandleResponse` completes on whichever arrives first and logs `"Received response for unknown
request"` for the other.

This predates the fixes and is arguably desirable (the client learns *why* rather than timing out).
Flagging it because `e0b853f14` moved this path onto `ReliableOrdered`, making the second send
*guaranteed* to arrive rather than best-effort, and because the `MaxPacketSize` guard — one of the
four untested behaviors in the deferred list above — is what makes it reachable. Not asserted as
broken; no test written.

**Disposition: DEFERRED, and tracked** in `granville/ROADMAP.md` row **1.2b**, under *Behavior*.
Not fixed here: the finding is pre-existing rather than a regression from WP-B, and it poses a
design question (is the second response a bug or a diagnostic?) that this fix pass has no mandate to
settle. It stays with 1.2b rather than 1.5 because what makes it reachable is the `MaxPacketSize`
outbound guard — already the first item in that row — not turn-based execution. Whichever way it is
resolved, it needs a test, and today it has none.

---

## Summary

| Item | Claimed | Verified? |
|---|---|---|
| Finding #1 — retry `MessageId` reuse | FIXED | ✅ test fails pre-fix, isolated to its own fix, no regressions |
| Finding #2 — `RpcMethodAttribute` default | FIXED | ✅ same |
| Finding #3 — control-plane delivery mode | FIXED, upgraded to CONFIRMED | ✅ same; commit message slightly overstates the exception-path scope |
| Grep-gate on options/attribute properties | accurate | ✅ re-verified, plus `MaxConcurrentRequests` / `EnableReliableDelivery` confirmed deleted |
| Missing test coverage | DEFERRED | ❌ **not tracked anywhere** — the deferral exists only in the document that made it |

New findings: **N1** (HIGH, confirmed with a reproduction — retry defaults to 3 attempts, silently
converting every consumer to at-least-once dispatch with ~123s worst-case failure latency),
**N2** (MEDIUM — the new retry test depends on D5's concurrent-dispatch defect and will fail when
D5 is fixed), **N3**/**N4**/**N5** (LOW — coverage gap on the server-side resolver, doc rot at three
sites, and a pre-existing double-response path).

All temporary probe tests written during this review were removed; the working tree is clean and the
suite is back to 50/50.

---

## Round-2 dispositions (fix pass, commits `a78ae3da1..da25eb628`)

| Finding | Severity | Disposition |
|---|---|---|
| **N1** — retries on by default; `Unreliable` methods replayed | HIGH | **FIXED** — `a78ae3da1` (breaking, `!`): `MaxRetryAttempts` defaults to `0`; `Unreliable` never retried. `RetryPolicyTests` covers both. `RetryDelayMs` deliberately left at 1000ms. |
| **N2** — `RetryCorrelationTests` depends on D5's concurrent dispatch | MEDIUM | **DEFERRED, tracked** — ROADMAP 1.2b; the D5 dependency is documented at the test's own doc comment so the future failure reads as a stale test, not a retry regression. |
| **N3** — server-side success-response mode had no permanent test | LOW | **FIXED** — `5540002e8` promotes the probe to `ServerResponseDeliveryModeTests`. |
| **N4** — doc rot at three sites | LOW | **FIXED** — `a78ae3da1`, `da25eb628`; all three comments corrected, dead initializer removed. |
| **N5** — outer catch can emit a second response | LOW, pre-existing | **DEFERRED, tracked** — ROADMAP 1.2b (*Behavior*). A design question, not a WP-B regression; needs a test whichever way it resolves. |

No round-2 finding was rejected or disputed. With N1's fix landed and N2/N5 tracked outside this
document, **WP-B is closed**; the plan's stop rule (bring surviving undisputed findings to a human)
is not triggered.
