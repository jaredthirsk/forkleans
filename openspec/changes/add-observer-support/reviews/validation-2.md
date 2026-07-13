# Validation-2 — independent revalidation of add-observer-support (WP1.9)

**Fix range reviewed:** 2cf0ddc8c..39832ad0a (base: dab9d0085).

## Verdict

**Not ready for closure.** The round-1 fixes materially close F1, F2, F4, F5, F6, and F7, but
F3 is still incomplete: delete/stop can return in the gap after the final stopped check and before
IInvokable.Invoke() begins. An independent reconnect pass also found that a delayed handshake ack
from the superseded physical connection can complete the replacement attempt and re-authorize the
old connection. Finally, F8's claimed regression test is non-discriminating: the test passes on
the pre-fix revision, so it does not prove the stated regression.

## Disposition verification

| Finding | Result | Evidence |
|---|---|---|
| F1 — bounded/authorized registration | **Verified.** | The server rejects add controls, authorizes before RegisterObserverArguments, and atomically bounds snapshots/batches. On dab9d0085, backported Observer_Add_Control_Cannot_Allocate_A_Server_Registration failed (route was allocated), and Authorization_Denial_Does_Not_Register_Observer_Arguments failed (the denied request retained its route). The new cap test passes on the fix; its new option/registry constructor does not exist on the base revision, whose registry has no limit at all. |
| F2 — overload must not unregister | **Verified.** | The typed rejection is non-destructive for overload and the extended bounded-queue test passes on the fix. Its final post-drain callback failed on dab9d0085, because the old unconditional rejection handler removed the route. |
| F3 — deletion/shutdown lifetime | **Partially verified; see V2-1.** | The supplied delete-after-SetTarget regression fails on the base revision and passes on the fix; the stop test matches the base StopAsync wait on entry completion. However, the new implementation leaves a final unguarded check→Invoke window. |
| F4 — snapshot/delete resurrection | **Verified.** | Delete_During_Reconnect_Handshake_Does_Not_Resurrect_The_Route fails on dab9d0085 and passes on the fix. Per-physical-handshake snapshot reconciliation is present. |
| F5 — lying invokable | **Verified.** | Lying_Invokable_Cannot_Invoke_A_NonObserver_Method fails on the base (the target's non-observer method runs) and passes on the fix. The allow-list now requires a locally generated invokable type plus an interface method. |
| F6 — stale physical callback | **Verified for delayed callbacks; see V2-2 for delayed acks.** | The fake-transport Superseded_Physical_Connection_Cannot_Replay_A_Late_Callback fails on the base ([1, 1]) and passes on the fix. Receive admission compares the delivering RpcConnection instance. |
| F7 — callback during manifest update | **Verified.** | Reconnect_Callback_Is_Admitted_While_Manifest_Update_Is_Still_Completing times out on the base and passes on the fix. Protocol/contract validation installs callback admission before the manifest await. |
| F8 — weak target after admission | **Implementation appears fixed, but its claimed regression is not verified; see V2-3.** | The fixed queue path conditionally removes the exact entry and sends UnknownTarget. However, the supplied Target_Collected_After_Admission_Removes_The_Server_Route test also passes when backported unchanged to dab9d0085; it is therefore not evidence that the fix changed this behavior. |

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
- Delete_Does_Not_Let_An_Admitted_Callback_Start_After_It_Returns — the custom invokable ran
  after deletion returned.
- Delete_During_Reconnect_Handshake_Does_Not_Resurrect_The_Route — the stale server route
  remained registered.
- Lying_Invokable_Cannot_Invoke_A_NonObserver_Method — the non-observer target method ran.
- Superseded_Physical_Connection_Cannot_Replay_A_Late_Callback — a replay yielded [1, 1].
- Reconnect_Callback_Is_Admitted_While_Manifest_Update_Is_Still_Completing — the callback did
  not arrive before the gated manifest-update timeout.

The cap regression is necessarily source-incompatible with the base because the option and cap do
not exist there. Its current test passes and direct base inspection confirms that both
ReplaceSnapshot and RegisterMany were unbounded.

## New findings

### V2-1 — [Medium, lifecycle/correctness, confirmed] Delete or stop can still return before a dequeued callback starts

**Where:** RpcObserverDirectory.Entry.ProcessQueueAsync,
src/Rpc/Orleans.Rpc.Client/RpcObserverDirectory.cs:333-348.

The fix performs SetTarget, takes _queueLock, observes _stopped == false, releases that lock, and
only then calls invokable.Invoke(). There is no started/generation marker committed under the lock.
The following interleaving remains possible:

1. The queue worker completes the final _stopped check and releases _queueLock.
2. DeleteObjectReference removes the entry, calls Entry.Stop, acquires the lock, sets _stopped,
   and returns to the application.
3. The worker calls IInvokable.Invoke() and enters application code.

That is precisely a callback beginning after deletion returned, contrary to the published observer
requirement and the F3 disposition. The existing gated test only makes delete win while SetTarget
is blocked; it has no gate after the final check, so it misses this remaining window.

**Required direction:** introduce an actual callback-start linearization state synchronized with
stop/delete (and a deterministic post-check regression), or otherwise revise the documented
guarantee to match an intentionally weaker boundary. Do not hold the queue lock across arbitrary
synchronous user code, since that would reintroduce the shutdown hang which F3 correctly fixed.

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

### V2-3 — [Low, regression coverage, confirmed] F8's supplied test passes on the pre-fix revision

Target_Collected_After_Admission_Removes_The_Server_Route passed when copied unchanged to
dab9d0085. The test should have failed if it were proving the stated F8 delta, but it does not.
The production fix itself is directionally correct — the new work item carries a rejection callback
and reports UnknownTarget when queue execution finds the weak target gone — but the claimed
pre-fix regression proof does not hold. Replace the test with a controlled server-route probe that
demonstrates the pre-fix route survives the exact post-admission weak-target transition, then fails
before the fix and passes after it.

## Verification run

- dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore --filter
  FullyQualifiedName~ObserverTests: **24 passed**.
- dotnet test test/Rpc/Orleans.Rpc.Security.Tests/Orleans.Rpc.Security.Tests.csproj --no-restore:
  **12 passed**.
- openspec validate rpc-observers --strict: **valid**.

I also invoked the unfiltered RPC test project twice (dotnet test and dotnet vstest), including once
excluding TransportStress; this harness returned after test discovery without a completion summary.
I therefore do not treat it as a successful full-suite gate. The focused observer and security
results above are the completed evidence for this review.
