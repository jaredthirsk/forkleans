Fix commits: e2d630064..e2d630064

# Validation-2 — re-validation of `rework-async-enumerable-streaming`

**Reviewer:** WP1.8 Stage 4 (fresh validation), 2026-07-12
**Fix range:** `c29b8550e..c29b8550e` (taken from the prepended line in
`validation-1.md`)
**Baseline:** `9cf075380` (`test(rpc): WP-P validation-1 adversarial review of
async-enumerable streaming`)

## Stage 5 fix-pass disposition (2026-07-12)

- **N1 — fixed.** Independently reproduced with the permanent
  `Orphan_Teardown_Blocks_A_Successor_Activation_Until_The_Advance_Completes`
  regression before changing the implementation. The test drives
  `IAsyncEnumerableGrainExtension.StartEnumeration` directly, receives a heartbeat
  from a test-gated non-cooperative advance, then abandons the enumeration. At the
  pre-fix `b69053293` baseline the sweep logged expiry and a successor `Ping`
  completed while that advance was still blocked; the test failed on
  `Assert.NotSame` after 3.57 seconds, confirming the reported activation overlap.
  The sweep now registers an activation-owned cleanup completion under the same
  lock which removes the entry, then performs the existing safe disposal outside
  the lock. Activation-wide disposal snapshots and awaits every registered cleanup,
  and an already-queued sweep exits after deactivation begins. Therefore the
  cancellation/await-pending-advance/dispose discipline is unchanged, but an
  expired iterator cannot escape activation lifetime accounting. The same tracking
  also closes the other fire-and-forget cleanup path for a rejected duplicate id.
  The regression now proves that the successor remains blocked, releases the
  non-cooperative advance, observes iterator `finally`, and then receives `pong`.
  No finding was rejected or deferred.

Stage 5 verification: the new regression passed once immediately after the fix and
three consecutive stress reruns; `StreamingTests` passed **18/18** against both stock
Microsoft Orleans and the retained Granville Orleans flavor; the full stock
`Orleans.Rpc.Tests` gate passed **152/1 skipped/0 failed**; Security passed
**12/12**; and `openspec validate rework-async-enumerable-streaming --strict` passed
(the optional PostHog flush still could not resolve its sandboxed network endpoint).

## Stage 6 final verification (2026-07-12)

**Reviewer:** WP1.8 Stage 6 (fresh final verification)
**Final-fix range:** `e2d630064..e2d630064`

Every disposition holds. The Stage 5 N1 regression was applied in a disposable
worktree to its exact parent, `b69053293`, and failed as intended: a successor
`Ping` completed before the test released the non-cooperative pending advance. The
same permanent regression passes in the current 18-test streaming suite.

The preceding dispositions were also independently checked. With the F1–F4 test
additions over the exact pre-fix `9cf075380` server source, all four tests failed
for their recorded conditions; all pass in the current suite. F5 and F6 pass at
`9cf075380`, confirming they are coverage closures rather than behavioral fixes.
There are no rejected or deferred dispositions.

`StreamingTests` passed **18/18** against stock Microsoft Orleans and **18/18**
against the retained Granville Orleans flavor. The full, correctly restored stock
`Orleans.Rpc.Tests` gate passed **152/1 skipped/0 failed** (the existing Ruffles
stress skip), and `Orleans.Rpc.Security.Tests` passed **12/12**.

The final-fix diff changes only the async-enumerable extension and its dedicated
regression support. Its detached-cleanup completion is registered under the
enumerator lock before the entry becomes unreachable, sweep callbacks stop once
deactivation has begun, and activation disposal snapshots and awaits those
completions before it can finish. This preserves cancel/await-pending-advance/
dispose ordering and prevents both orphan expiry and duplicate-id rejection from
escaping activation lifetime accounting. No lifecycle regression was found.

**Final result: WP1.8 is validated and ready for its human closure/archive decision.**

## Verdict

The six Validation-1 dispositions hold. F1–F4 each have a permanent regression
test which was backported unchanged (apart from the test probe's required tracking
field) to the detached pre-fix baseline and **all four failed there**; they all pass
at `c29b8550e`. F5 and F6 were correctly labelled coverage closures rather than code
defects: their tests were introduced by the validation commit which is the pre-fix
baseline, and they pass at both endpoints as expected. There are no rejected or
deferred findings to audit.

However, the fresh lifecycle pass found one new confirmed Medium/High defect, N1:
orphan expiry can detach a non-cooperative pending iterator from activation
lifecycle accounting. The expiry path starts its safe-disposal task fire-and-forget,
then permits the activation to deactivate and be replaced before that task (and the
old iterator) has finished. Stage 5 is required.

## Disposition verification

### F1 — verified fixed: default-deny continuation and teardown authorization

`Authorized_Stream_Polls_And_Teardown_Bypass_Default_Deny_Filter` failed on the
pre-fix baseline when the second poll was denied as
`IAsyncEnumerableGrainExtension.MoveNext<T>`; the proxy's teardown was likewise
denied. It passes at `c29b8550e`, consumes three items, and observes the server-side
`finally`. The narrowly-scoped bypass in `RpcConnection.AuthorizeRequestAsync` is
consistent with D-8: it applies only to the framework extension's `MoveNext` and
`DisposeAsync`; `StartEnumeration` is still unwrapped and authorized as the app
method, and unknown ids still reach the extension's missing-enumerator result.

### F2 — verified fixed for activation-level deactivation

`Deactivation_Wakes_A_Parked_Stream_Poll_Within_The_Deactivation_Budget` failed on
the pre-fix baseline: the 500 ms deactivation budget elapsed and the producer had
not reached `finally` after the test's two-second observation window. It passes at
the fix commit. `BeginDeactivation` atomically stops new starts and completes every
entry's deactivation signal before the turn drain; `PollAsync` ends the parked turn,
after which normal extension teardown cancels and disposes the iterator. This keeps
the required no-overlap ordering for a cancellation-cooperative producer.

The disposition's server-shutdown qualification is deliberate and holds: the code
does not signal parked polls for `ShuttingDown`, so a server-side synthetic
missing-enumerator response cannot beat transport loss. The existing
`Server_Kill_Mid_Stream_Faults_Consumer_Promptly` coverage remains green in the
post-fix Streaming suite and preserves the specified `RpcConnectionLostException`
contract. This is an accepted semantic trade-off, not an untracked deferral.

### F3 — verified fixed: an active long poll is not swept

`Orphan_Sweep_Does_Not_Expire_An_Active_Long_Poll` failed on the pre-fix baseline:
the 250 ms expiry sweep removed its three-second long poll. It passes at the fix
commit. `ActivePolls` is incremented under the enumerator-table lock before every
call into `MoveNextCoreAsync`, decremented in `PollAsync`'s `finally`, and checked by
the sweep under that same lock. The last-seen timestamp is refreshed at poll
completion, closing the post-wait timing gap. N1 below is a separate defect in the
idle-expiry disposal handoff, not a failure of this active-poll guard.

### F4 — verified fixed: type-mismatched poll tears down the entry

`Type_Mismatched_Poll_Disposes_The_Server_Enumerator` failed on the pre-fix
baseline: it received `InvalidCastException`, but the producer's `finally` had not
run by the two-second deadline. It passes at the fix commit. The mismatched entry is
removed while holding the table lock and is then cancellation/disposed before the
same `InvalidCastException` is returned. The normal generated client still uses the
matching type; this covers the hostile/malformed protocol path without changing its
observable error type.

### F5 — verified: overload coverage is a true coverage closure

`Overloaded_Streaming_Methods_Resolve_By_Invokable_Identity` was added in
`9cf075380`, before the fix range, and passes in the post-fix 17-test Streaming suite.
It correctly passes on both endpoints because it validates existing invokable-based
dispatch rather than a behavior repaired by `c29b8550e`.

### F6 — verified: slow-consumer backpressure coverage is a true coverage closure

`Slow_Consumer_Does_Not_Let_A_Fast_Producer_Buffer_Ahead` was likewise added in
`9cf075380` and passes in the post-fix Streaming suite. Its assertion that a
batch-size-one producer has yielded no more than the consumer's pulls is sound, and
it correctly passes before and after the fix range because this was not a behavioral
defect.

## New finding

### N1 — [Medium/High, CONFIRMED] Orphan sweep can allow a live iterator to outlast its activation and overlap a successor

**Where:** `RpcAsyncEnumerableGrainExtension.SweepExpired` (removes the entry and
fires `_ = DisposeEntrySafeAsync(kvp.Value)`) together with
`RpcAsyncEnumerableGrainExtension.DisposeAsync` (only sees entries still in
`_enumerators`) and `SimpleRpcGrainContext.DeactivateCoreAsync` (relies on that
extension disposal to finish before `OnDeactivateAsync` and a successor).

**Failure mode:** the sweep removes an idle entry under `_lock` and starts
`DisposeEntrySafeAsync` without retaining or awaiting its task. That method correctly
cancels the entry's CTS and waits for a pending `MoveNextAsync` before disposing, but
a producer is allowed to ignore the cancellation token. Once the entry has been
removed, a later activation deactivation observes an empty table, returns from
extension disposal, runs `OnDeactivateAsync`, and completes `Deactivated` while the
old iterator's `MoveNextAsync` is still pending. The catalog can then construct a
successor activation for the same grain id. This violates the change's D-6/no-overlap
promise that enumerators stop before the teardown hook and that an old activation
does not overlap its successor.

**Empirical reproduction:** an isolated temporary test at `c29b8550e` configured
`AsyncEnumerableMoveNextTime = 100 ms`, expiration = 250 ms, activation collection
age = 1.3 s, and collection quantum = 100 ms. It directly started
`CountedWithDelay(1, 60_000)` through the public extension, received its heartbeat,
then deliberately made no later poll or teardown call. The server logged expiration
at the one-second sweep. At 2.5 seconds a `Ping` to the same grain completed (the
successor had started) even though the old iterator's non-cancellable 60-second
`MoveNextAsync` could not have completed. The probe fails with `Assert.NotSame()` on
the completed `Ping` task; without the defect, `RpcCatalog.InvokeAsync` would wait
for the predecessor's `Deactivated` task and the ping would remain pending.

**Why F3 does not protect this:** its `ActivePolls` guard correctly prevents a sweep
while a client is actively awaiting a poll. The failure begins after a heartbeat has
ended that request (`ActivePolls == 0`) and the client then vanishes. The entry is
rightly eligible for expiry; what is wrong is allowing the asynchronous iterator
teardown it starts to escape the activation's lifetime accounting.

**Suggested direction (not applied):** retain disposal tasks for entries removed by
the expiry sweep and make activation-wide disposal await both table entries and those
in-progress orphan teardowns before `OnDeactivateAsync`/`Deactivated` can complete.
The design must keep the current legal-disposal discipline (cancel, await pending
advance, then dispose) and must not merely block the sweep: unpolled streams still
need expiry. A permanent regression should use the reproduction above and prove that
the successor cannot serve `Ping` until the non-cooperative advance settles (or the
process is stopped).

## Verification performed

- Detached pre-fix worktree at `9cf075380`, with only the F1–F4 permanent test and
  probe changes backported: **4 failed / 0 passed**, each failing for the claimed
  original condition.
- Current fix range, the same four tests: **4 passed / 0 failed**.
- Current `StreamingTests`: **17 passed / 0 failed** (includes F1–F6 and the
  server-kill regression).
- Current `Orleans.Rpc.Security.Tests`: **12 passed / 0 failed**.
- `openspec validate rework-async-enumerable-streaming --strict`: passed. The CLI's
  optional PostHog telemetry flush could not resolve its network endpoint after the
  successful validation; it did not affect the zero exit status.
- The wider RPC test gate was started with the two documented reconnection timing
  flakes excluded, but its complete result could not be captured in the sandbox run:
  the sandbox blocks MSBuild's local named-pipe workers, and the elevated runner
  returned only partial output before its outer tool budget. This does not affect the
  focused gates above or N1's isolated deterministic reproduction.
