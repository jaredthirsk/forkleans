Fix commits: 2cf0ddc8c..39832ad0a

# Validation-1 — adversarial review of `add-observer-support` (WP1.9)

**Scope:** observer implementation and follow-up commits `e4bb29936..7610223bd`, assessed against ROADMAP WP1.9, the archived change at `openspec/changes/archive/2026-07-13-add-observer-support/`, and the published `rpc-observers`, `rpc-client-resilience`, and `rpc-contract-validation` specs. The prompt names the pre-archive path; this report is written there as requested.

**Method:** traced client directory/receive, server registry/send, handshake/reconnect, and generated-invokable validation paths. This report intentionally lists defects and test gaps only. No runtime code was changed.

## Test work and verification

- Added `Blocked_Callback_Does_Not_Block_A_Later_Serial_Grain_Turn`: a blocking local callback does not block the next request in that non-reentrant grain's WP1.5 queue.
- Added `ReRegistration_Replaces_The_Old_Route_And_Stale_Close_Cannot_Remove_It`: models the old-route/new-route ownership race and proves registry reverse ownership does not remove the replacement route or retain a duplicate.
- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore`: **175 passed, 1 skipped** (expected Ruffles stress skip).
- `dotnet test test/Rpc/Orleans.Rpc.Security.Tests/Orleans.Rpc.Security.Tests.csproj --no-restore`: **12 passed**.

### Fix-pass verification

Each finding below was independently reproduced with a failing regression before its fix.

- `dotnet test test/Rpc/Orleans.Rpc.Tests/Orleans.Rpc.Tests.csproj --no-restore`: **185 passed, 1 skipped** (expected Ruffles stress skip).
- `dotnet test test/Rpc/Orleans.Rpc.Security.Tests/Orleans.Rpc.Security.Tests.csproj --no-restore`: **12 passed**.
- `openspec validate rpc-observers --strict`: **valid**.

## Findings (ranked by severity)

### F1 — [High, security/availability, confirmed] A handshaken client can allocate an unbounded server observer registry, including through calls authorization later denies

**Where:** `RpcServer.HandleObserverRegistration` (`src/Rpc/Orleans.Rpc.Server/RpcServer.cs`, ~474–510), `RpcConnection.ProcessRequestAsync` / `RegisterObserverArguments` (`RpcConnection.cs`, ~118–160 and ~233–255), and `RpcObserverRegistry`.

**Failure:** A protocol-v3 client can send unlimited `RpcObserverRegistration` packets with `Remove = false` and distinct well-formed ids for its own handshaken client-id. The client runtime does not use this add-control path: it adds references from handshake snapshots and request arguments. Nevertheless, the server adds every id to both unbounded dictionaries. A packet-size limit bounds only one increment; a client that keeps its connection alive can exhaust server memory.

The request path has the same flaw even without the unused add control. It invokes `RegisterObserverArguments(invokable)` before `AuthorizeRequestAsync`. An authorization-denied call containing an observer argument therefore still consumes a registry entry. This makes the authorization filter ineffective as a resource-allocation boundary.

**Spec impact:** The registry is required to represent live, connection-scoped registrations with deterministic cleanup, not an unbounded client-writable cache. The design says registrations arise from authenticated/handshaken requests; application authorization cannot be bypassed for allocation.

**Original suggested direction:** remove arbitrary add controls, cap snapshot and per-connection registrations, and authorize before registering immediately before application dispatch. Add hostile add-control flood, large snapshot, and denied observer-bearing-request tests.

**Disposition: fixed.** `Observer_Add_Control_Cannot_Allocate_A_Server_Registration` and
`Authorization_Denial_Does_Not_Register_Observer_Arguments` reproduced both allocation paths.
Add controls are now rejected, request arguments are registered only after authorization, and
snapshot/request registration is atomically capped by the validated positive
`RpcServerOptions.MaxObserverRegistrationsPerConnection`. The cap is covered by
`Observer_Registrations_Are_Capped_Per_Connection`.

---

### F2 — [High, correctness/liveness, confirmed] A temporary full callback queue permanently unregisters a still-live observer

**Where:** `OutsideRpcClient.HandleObserverRequest` (`OutsideRpcClient.cs`, ~1563–1628) and `RpcServer.HandleObserverRejection` (`RpcServer.cs`, ~513–534).

**Failure:** `Entry.TryEnqueue` reports a full queue through `RpcObserverRejection`. The server has no rejection kind and unconditionally executes `_observerRegistry.Remove(rejection.ObserverId, connection)`. A slow healthy client receives a burst, rejects one item because `MaxPendingObserverCallbacks` is full, drains its queue, and then is permanently unreachable. Every later notification is a server-side drop.

This is trivially triggered by supported queue bounding and allows a confused or malicious server to disable a subscription with one burst. The current `Callback_Queue_Is_Bounded_And_Does_Not_Hold_Grain_Turn` test stops after releasing the queue, so it does not send the decisive next notification.

**Spec impact:** `rpc-observers` requires overflow to reject the *new callback* while later callbacks continue once capacity returns. Only definitive stale-target rejections should remove an address; overload is transient.

**Original suggested direction:** make rejection a closed enum (`UnknownTarget`, `InterfaceMismatch`, `InvalidInvokable`, `Overloaded`, `Stopped`); remove routes only for stale-target reasons; add an overflow-then-recovery delivery regression.

**Disposition: fixed.** The existing bounded-queue test was extended to send another callback
after capacity returns and reproduced the missing delivery. Rejections now carry a closed
`RpcObserverRejectionKind`; the server removes routes only for definitive unknown/stopped targets,
while overload and validation rejections preserve the route.

---

### F3 — [Medium/High, lifecycle/availability, confirmed] Delete and shutdown can still invoke a callback after local lifetime ended, and a blocking callback can block shutdown forever

**Where:** `RpcObserverDirectory.Entry.Stop` / `ProcessQueueAsync` (`src/Rpc/Orleans.Rpc.Client/RpcObserverDirectory.cs`, ~260–357), `RpcObserverDirectory.StopAsync`, and `OutsideRpcClient.StopAsync`.

**Failure:** `ProcessQueueAsync` dequeues under `_queueLock`, then releases the lock before weak-target lookup, `SetTarget`, and `Invoke`. `DeleteObjectReference` or `StopAsync` can call `Entry.Stop` in that gap. `Stop` disposes queued work only; it does not cancel or recheck the already-dequeued item. That item can execute application code after deletion or after shutdown began.

`StopAsync` waits for every entry completion, but the currently executing observer callback supplies no cancellation and the caller's stop token is not used for that wait. A callback blocked forever prevents host shutdown forever; `Dispose` synchronously calls `GetResult()` on the same wait.

**Spec impact:** task 2.5 requires stop/dispose to clear callback work without callbacks executing after shutdown. D3 calls local deletion authoritative even when control messages race disconnect.

**Original suggested direction:** advance an entry generation on delete/stop and recheck it immediately before invoking; invalidate already-admitted work; bound or decouple shutdown waiting. Add a coordinated post-dequeue delete/stop test which proves target code is not entered.

**Disposition: fixed.** `Delete_Does_Not_Let_An_Admitted_Callback_Start_After_It_Returns`
reproduced the post-delete start, and
`Client_Stop_Is_Not_Blocked_By_A_NonReturning_Observer_Callback` reproduced the shutdown hang.
Callback start is now linearized with entry stop after target preparation, queued work is
invalidated, and client stop no longer awaits already-running synchronous application callbacks.

---

### F4 — [Medium, reconnect/delete race, confirmed by ordering] Delete concurrent with handshake snapshotting can resurrect a deleted server route indefinitely

**Where:** `OutsideRpcClient.SendHandshake` (~936–958), `RpcObserverDirectory.GetLiveObserverIds`, and `OutsideRpcClient.SendObserverDeregistration` (~1533–1555).

**Failure interleaving:**

1. A new or replacement connection captures live observer **O** in `GetLiveObserverIds()` while building its handshake.
2. The application deletes **O**. Local removal works, but deregistration iterates only already-validated connections; the new connection is skipped while handshaking.
3. The pre-built handshake reaches the server and `ReplaceSnapshot` registers **O**. No tombstone or second delete is sent after the connection validates.

The server retains a locally deleted address until a later callback happens to be rejected or the server detects connection closure. The same race exists on initial connect. With one-sided/silent loss, the old connection can retain other stale ids because a replacement snapshot clears only the replacement connection's ownership set.

**Spec impact:** D3 promises reliable best-effort deregistration and authoritative local removal. The per-connection cleanup requirement does not permit an idle deleted id to leak forever because deletion crossed handshake construction.

**Original suggested direction:** serialize snapshot capture/delete by directory generation, or retain delete tombstones until every replacement handshake acknowledges a newer generation. Add a transport-gated snapshot-then-delete test.

**Disposition: fixed.** `Delete_During_Reconnect_Handshake_Does_Not_Resurrect_The_Route`
reproduced the stale route by gating acknowledgment processing. The client now retains the exact
snapshot for each physical handshake and, before reconnect completion, reliably deregisters every
replayed id which is no longer locally live.

---

### F5 — [Medium, server-to-client dispatch security, confirmed] “Exact method” validation trusts invokable-supplied metadata and never proves the method is a member of the registered observer interface

**Where:** `OutsideRpcClient.HandleObserverRequest` (~1582–1604) and `RpcObserverDirectory.Entry.ProcessQueueAsync`.

**Failure:** The client checks the message interface id, then trusts `IInvokable.GetInterfaceType()` and `GetMethod()`. It only requires the claimed interface to equal the registered CLR interface and the claimed method to return `void`. It never verifies that the `MethodInfo` is a method of that exact observer interface (including inherited methods), nor that the concrete invokable is the generated invokable for that method. The next stage assigns the local target and executes the server-supplied invokable.

A normal generated invokable reports honest metadata, masking the hole. The specified boundary must fail closed against a malicious or confused server. A serializer-admitted custom `IInvokable` can claim the correct observer interface/void method while using `SetTarget`/`Invoke` to call another void member on the same local implementation. Exact object-id validation protects unrelated objects, but does not protect arbitrary methods on the selected object.

**Spec impact:** `rpc-observers` requires both invokable interface *and method* to match the registered observer interface, not merely attacker-controlled metadata shaped like one.

**Original suggested direction:** resolve the complete registered interface method set and require a stable invokable/method identity from that set before enqueue. Add a serializer-registered lying-invokable regression which attempts a non-observer void method and must be rejected without target execution.

**Disposition: fixed.** `Lying_Invokable_Cannot_Invoke_A_NonObserver_Method` registered a custom
serializer-admitted invokable which reported honest metadata while targeting a non-observer method,
and reproduced application-code execution. Each directory entry now admits only concrete
Orleans-generated invokable types aliased to the registered observer interface and exact methods
from that interface.

---

### F6 — [Medium, reconnect isolation, credible race] Callback admission is keyed by logical server id instead of a validated physical connection generation

**Where:** `RpcConnection.OnTransportDataReceived` (`src/Rpc/Orleans.Rpc.Client/RpcConnection.cs`, ~67–75) rewrites all event ids to `ServerId`; `OutsideRpcClient._validatedHandshakes` and `HandleObserverRequest` use that same id.

**Failure:** Reconnect replaces the transport while preserving logical `serverId`. Once the replacement handshake validates, a late callback from the superseded transport is accepted as if the replacement connection had validated it. There is no epoch, transport-instance comparison, or server connection nonce. That violates the requirement that a server-initiated call be admitted only after *that connection's* handshake validation.

The current LiteNetLib teardown narrows this window but does not close it, and queued/encrypted/future transports make it more likely. This is the missing subscriber-side monotonic connection generation already identified as WP1.3b follow-up.

**Original suggested direction:** bind receive admission to a physical generation/nonce recorded only after that connection's ack. Add a fake-transport test that delays an old callback until a replacement validates; it must reject it.

**Disposition: fixed.** `Superseded_Physical_Connection_Cannot_Replay_A_Late_Callback` used a fake
transport to retain and replay the old physical connection's receive delegate after replacement
validation, confirming the race. Handshake validation and observer receive admission are now bound
to the exact `RpcConnection` instance; rejections also return only over their source connection.

---

### F7 — [Medium, reconnect race, credible] The server can send immediately after replay ack while the client still considers the replacement unvalidated, then client rejection deletes the fresh route

**Where:** server `HandleHandshake` / `EnableObserverCallbacks` (`RpcServer.cs`, ~232–278), client `HandleHandshakeAck` (`OutsideRpcClient.cs`, ~785–878), and the unconditional removal in `HandleObserverRejection`.

**Failure:** The server registers the replay snapshot before sending its ack and enables callbacks immediately after its send. The client writes `_validatedHandshakes[serverId]` only after protocol validation, zone refresh, service resolution, and awaited manifest update. ReliableOrdered packet order does not impose completion order on the client's `async void` receives: if manifest-update locking yields, an observer request can run first, be rejected as “before handshake validation”, and cause the server to remove the just-replayed route.

**Spec impact:** The resilience requirement promises callback addressability resumes automatically after transient reconnect. This interleaving makes the first callback destroy the replayed address, so all later callbacks drop until application re-subscribes.

**Original suggested direction:** install a receive-generation admission token before any ack-processing await while delaying only the public `Connected` event; or require an explicit client-ready acknowledgement before enabling callbacks. Add a manifest-update gate regression.

**Disposition: fixed.** `Reconnect_Callback_Is_Admitted_While_Manifest_Update_Is_Still_Completing`
gated manifest refresh and reproduced the rejected first callback. The exact physical connection is
now admitted immediately after synchronous protocol/contract validation and before manifest awaits;
public handshake completion and `Connected` remain delayed until all reconciliation completes.

---

### F8 — [Low, cleanup gap, confirmed] A weak observer target can disappear after admission without sending stale-route rejection

**Where:** `RpcObserverDirectory.TryGet` and `Entry.ProcessQueueAsync`.

**Failure:** `TryGet` observes the target alive before enqueue. It can be collected after that check; `ProcessQueueAsync` logs the collection and disposes the invokable but neither removes the directory entry nor sends `RpcObserverRejection`. The server retains and continues sending to the dead route.

**Original suggested direction:** conditionally remove the exact entry when queue execution discovers collection and send a stale-target rejection. Add a GC-forced weak-reference cleanup regression.

**Disposition: fixed.** `Target_Collected_After_Admission_Removes_The_Server_Route` cleared the weak
target after queue admission and reproduced the leaked route. Queue execution now conditionally
removes the exact directory entry and sends an `UnknownTarget` rejection, which removes the server
route.

## Test-coverage note: end-to-end repeated transport churn remains unverified

I initially ran the stronger variant of the re-registration test by stopping/reconnecting the live client transport twice and checking server registry cardinality and exactly-once delivery after each reconnect. The second churn hit a `NullReferenceException` in the pre-existing `LiteNetLibClientTransport.StopAsync` torn `_netManager` read (lines 147–155), while the concurrent loss handler was also stopping it. ROADMAP WP1.4b already records that transport race and it predates these observer commits, so I did not leave a flaky/failing observer test in this report-only commit. The permanent registry test covers the observer map race, but an end-to-end churn regression needs that transport bug fixed first.

**Disposition: deferred.** This is outside WP1.9 and remains tracked by ROADMAP WP1.4b. No
LiteNetLib runtime or test change is included in this fix pass.
