Fix commits: b42e266c0..fd070bd02

# Validation-2 — independent revalidation of add-observer-support (WP1.9)

**Fix range reviewed:** 2cf0ddc8c..39832ad0a (base: dab9d0085).

## Verdict

**Ready after the human lifecycle-spec decision.** V2-2 is fixed with a
physical-connection-bound handshake attempt and a discriminating delayed-ack regression. V2-3's
test is now discriminating and proves the original weak-target cleanup delta. V2-1 is
**resolved-by-decision**: `DeleteObjectReference`/stop unregisters the route and prevents new
callback admission or dequeue after it returns, but a callback already dequeued may run to
completion in application code afterwards. This intentionally matches Orleans' non-blocking
`DeleteObjectReference` semantics; no blocking start-linearization is added.

## Disposition verification

| Finding | Result | Evidence |
|---|---|---|
| F1 — bounded/authorized registration | **Verified.** | The server rejects add controls, authorizes before RegisterObserverArguments, and atomically bounds snapshots/batches. On dab9d0085, backported Observer_Add_Control_Cannot_Allocate_A_Server_Registration failed (route was allocated), and Authorization_Denial_Does_Not_Register_Observer_Arguments failed (the denied request retained its route). The new cap test passes on the fix; its new option/registry constructor does not exist on the base revision, whose registry has no limit at all. |
| F2 — overload must not unregister | **Verified.** | The typed rejection is non-destructive for overload and the extended bounded-queue test passes on the fix. Its final post-drain callback failed on dab9d0085, because the old unconditional rejection handler removed the route. |
| F3 — deletion/shutdown lifetime | **Verified; V2-1 resolved-by-decision.** | The published boundary is now explicit: delete/stop unregisters the route and prevents new admission or dequeue after return, while a callback already dequeued may finish in application code. The replacement regression proves both halves without requiring shutdown to wait for user code. |
| F4 — snapshot/delete resurrection | **Verified.** | Delete_During_Reconnect_Handshake_Does_Not_Resurrect_The_Route fails on dab9d0085 and passes on the fix. Per-physical-handshake snapshot reconciliation is present. |
| F5 — lying invokable | **Verified.** | Lying_Invokable_Cannot_Invoke_A_NonObserver_Method fails on the base (the target's non-observer method runs) and passes on the fix. The allow-list now requires a locally generated invokable type plus an interface method. |
| F6 — stale physical callback | **Verified for delayed callbacks and delayed acks.** | The fake-transport Superseded_Physical_Connection_Cannot_Replay_A_Late_Callback fails on the base ([1, 1]) and passes on the fix. V2-2 now binds handshake completion, callback admission, and loss handling to the exact current `RpcConnection`. |
| F7 — callback during manifest update | **Verified.** | Reconnect_Callback_Is_Admitted_While_Manifest_Update_Is_Still_Completing times out on the base and passes on the fix. Protocol/contract validation installs callback admission before the manifest await. |
| F8 — weak target after admission | **Verified; V2-3 fixed.** | The revised replay-based regression directly observes the directory count (rather than calling `TryGet`, which itself removes a dead target) and fails on dab9d0085 because the entry survives queue execution. It passes on the fixed path and confirms server-route removal too. |

The deferred repeated-transport-churn item remains tracked by ROADMAP WP1.4b, which explicitly
records the LiteNetLib torn _netManager read and the need to resolve or remove Ruffles before
unskipping its stress case. The disposition is therefore correctly tracked.

## Pre-fix test reproduction

I used a detached temporary worktree at dab9d0085 and backported the focused current regressions
without production changes. Each of these failed on the pre-fix source and passes in the current
24-test ObserverTests run:

- Observer_Add_Control_Cannot_Allocate_A_Server_Registration — assertion observed the arbitrary
  route allocated.
- Authorization_Denial_Does_Not_Register_Observer_Arguments — assertion observed the denied
  request's route allocated.
- Callback_Queue_Is_Bounded_And_Does_Not_Hold_Grain_Turn — the post-overflow callback never
  arrived.
- Delete_Prevents_New_Admission_And_Does_Not_Wait_For_A_Dequeued_Callback — the replacement
  regression proves the chosen Orleans-compatible non-blocking boundary rather than the withdrawn
  stronger method-entry guarantee.
- Delete_During_Reconnect_Handshake_Does_Not_Resurrect_The_Route — the stale server route
  remained registered.
- Lying_Invokable_Cannot_Invoke_A_NonObserver_Method — the non-observer target method ran.
- Superseded_Physical_Connection_Cannot_Replay_A_Late_Callback — a replay yielded [1, 1].
- Reconnect_Callback_Is_Admitted_While_Manifest_Update_Is_Still_Completing — the callback did
  not arrive before the gated manifest-update timeout.

The cap regression is necessarily source-incompatible with the base because the option and cap do
not exist there. Its current test passes and direct base inspection confirms that both
ReplaceSnapshot and RegisterMany were unbounded.

The round-2 regressions added in this fix pass also have pre-fix proof:

- `Superseded_Physical_Connection_Cannot_Complete_A_Replacement_Handshake` fails on ff8f9122b:
  replaying the retained old ack completes the replacement attempt before its held ack is released.
- `Target_Collected_After_Admission_Sends_A_Stale_Route_Rejection` fails on dab9d0085: after an
  accepted replay is held behind a blocking first callback, the old queue leaves the dead entry in
  the directory. The test observes `RpcObserverDirectory.Count` directly, avoiding `TryGet`'s
  independent cleanup side effect.

## New findings

### V2-1 — [Medium, lifecycle/correctness, resolved-by-decision] Delete or stop can still return before a dequeued callback starts

**Where:** RpcObserverDirectory.Entry.ProcessQueueAsync,
src/Rpc/Orleans.Rpc.Client/RpcObserverDirectory.cs:333-348.

The fix performs SetTarget, takes _queueLock, observes _stopped == false, releases that lock, and
only then calls invokable.Invoke(). There is no started/generation marker committed under the lock.
The following interleaving remains possible:

1. The queue worker completes the final _stopped check and releases _queueLock.
2. DeleteObjectReference removes the entry, calls Entry.Stop, acquires the lock, sets _stopped,
   and returns to the application.
3. The worker calls IInvokable.Invoke() and enters application code.

That scheduling window exists. It is not a safe implementation target while retaining the
requirement that shutdown never waits for arbitrary synchronous application code.

**Disposition: resolved-by-decision.** The human decision weakens the published guarantee to
Orleans' lifecycle boundary: after delete/stop returns, the route is unregistered and no new
callback is admitted or dequeued; a callback which was already dequeued may still enter or finish
application code. The documentation and `rpc-observers` specification now state that boundary
exactly. The replacement regression proves that deletion rejects a subsequent enqueue while it
returns without waiting for a previously dequeued callback to complete. No blocking
start-linearization is added.

### V2-2 — [Medium/High, reconnect integrity/liveness, confirmed by ordering] A delayed ack from the old physical connection can complete the replacement attempt

**Where:** OutsideRpcClient.HandleHandshakeAck,
src/Rpc/Orleans.Rpc.Client/OutsideRpcClient.cs:843-905.

The callback fix in F6 validates the physical connection for RpcObserverRequest, but
HandleHandshakeAck still accepts any ack for the logical serverId while a
_handshakeCompletions[serverId] entry exists. It does not require sourceConnection to equal the
connection manager's current replacement connection (nor otherwise bind the ack to the active
attempt).

After loss, a queued/replayed old ack can therefore arrive after the replacement has installed its
completion source but before the replacement ack. The old ack passes contract validation, writes
_validatedHandshakes[serverId] = oldConnection, completes the new handshake TCS, and lets the
connect path mark the new connection available. Subsequent callbacks on the new connection are
rejected as unvalidated, while delayed callbacks on the superseded connection are admitted. This
breaks the exact-physical-connection requirement and can leave recovered observer delivery dead
until another reconnect.

The existing F6 fake transport retains an old observer request only after a valid replacement ack;
it does not retain/replay the old handshake ack during the replacement attempt, so it cannot expose
this case.

**Required direction:** bind handshake completion and validation to the active RpcConnection
instance (for example, reject an ack unless it is still the connection manager's current
connection and the attempt TCS belongs to it). Add a fake-transport test which holds the
replacement ack, replays a captured old ack, and proves the attempt remains pending and the old
connection stays inadmissible.

**Disposition: fixed.** `b42e266c0` replaces the server-id-only completion with a
`HandshakeAttempt` bound to its exact `RpcConnection`; ack processing now first requires both the
active attempt and the connection manager's current physical connection. Validation failures leave
attempt-owned cleanup to that attempt rather than removing server-id-keyed replacement state.
Close/loss processing is likewise scoped to the current physical connection, so a delayed old
close cannot fault a replacement handshake. The new
`Superseded_Physical_Connection_Cannot_Complete_A_Replacement_Handshake` test holds the
replacement ack, replays a retained initial ack, verifies the client remains `Reconnecting`, then
releases the replacement ack and verifies callback delivery. It fails on ff8f9122b because the
stale ack completes the replacement attempt, and passes on the fix.

### V2-3 — [Low, regression coverage, confirmed] F8's supplied test passes on the pre-fix revision

Target_Collected_After_Admission_Removes_The_Server_Route passed when copied unchanged to
dab9d0085. The test should have failed if it were proving the stated F8 delta, but it does not.
The production fix itself is directionally correct — the new work item carries a rejection callback
and reports UnknownTarget when queue execution finds the weak target gone — but the claimed
pre-fix regression proof does not hold. Replace the test with a controlled server-route probe that
demonstrates the pre-fix route survives the exact post-admission weak-target transition, then fails
before the fix and passes after it.

**Disposition: fixed.** `fd070bd02` replaces the non-discriminating test with
`Target_Collected_After_Admission_Sends_A_Stale_Route_Rejection`. It replays an owned copy of a
real accepted server callback while a first callback holds the queue, clears the weak target, and
then asserts the worker removes the entry by inspecting `RpcObserverDirectory.Count` directly
before asserting the server route is removed. The direct count observation fails on dab9d0085,
whose worker only logged and disposed the callback; it passes with the existing exact-entry
removal plus `UnknownTarget` rejection path.

## Verification run

- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore --logger
  'console;verbosity=minimal'`: **186 passed, 1 skipped**.
- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore --filter
  'FullyQualifiedName~ObserverTests' --logger 'console;verbosity=minimal'`: **25 passed**.
- `dotnet test test/Rpc/Orleans.Rpc.Security.Tests/Orleans.Rpc.Security.Tests.csproj
  --no-restore --logger 'console;verbosity=minimal'`: **12 passed**.
- `openspec validate rpc-observers --strict`: **valid**.

## Final verification (Stage 6, 2026-07-12)

**Verdict: verified; no new WP1.9 finding.** Every F1–F8 disposition and the V2-1
resolved-by-decision lifecycle boundary holds. The Stage 5 patch was inspected in full:
`b42e266c0` binds the handshake completion, handshake validation, callback admission, and close/loss
cleanup to the exact current `RpcConnection`, and uses exact key/value removal so an old attempt
cannot delete replacement state. `fd070bd02`'s weak-target regression uses an owned replay and
observes `RpcObserverDirectory.Count` directly, so it remains discriminating rather than relying on
`TryGet` cleanup.

Completed runs on the final tree:

- `ObserverTests`: **33 passed**. This includes all callback delivery, bounded-queue, validation,
  delete/stop, weak-target, handshake, and reconnect-registration regressions.
- The 10 callback-delivery and disconnect/reconnect-registry tests were run **five consecutive
  times: 50 passed, 0 failed**. This includes replayed stale callback/ack, delete during the
  handshake, manifest-update admission, re-registration/stale-close ownership, and weak-target
  cleanup.
- `Orleans.Rpc.Security.Tests`: **12 passed**.
- `openspec validate rpc-observers --strict`: **valid**.

The unfiltered broad RPC runner again did not produce a completion summary after discovery. A
non-transport-stress retry exposed three unrelated fixed-port (`11721`) bind collisions in
`ReconnectionAdversarialTests`; each affected test passed when run alone. This is test-process
parallelism contention, not an observer assertion or a regression in the Stage 5 fix, so it does
not change the WP1.9 verdict and is not reported as a broad-suite pass.
