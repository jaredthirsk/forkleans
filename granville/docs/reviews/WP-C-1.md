Fix commits: ad5e0f236..8f2958447

# WP-C-1 — Adversarial review of the D8 transport-hardening commits

## Fix-pass dispositions (2026-07-09, Sonnet 5)

Every finding was independently re-verified before any change was made (per the fix-loop's
tiebreaker rule: a disputed finding is real iff a failing test demonstrates it). Summary:

| # | Finding | Severity | Disposition |
|---|---|---|---|
| 1 | Client `SendAsync` torn read of `_serverPeer` → NRE | LOW-MEDIUM | **Fixed** - snapshot to a local; regression test reproduces the pre-fix NRE deterministically and passes post-fix. |
| 2 | Value-blind eviction of live peer mappings | LOW | **Fixed** - value-checked removal (`TryRemoveIfCurrent`), by reference (see note below); 3 new unit tests, one of which documents the pre-fix bug directly. |
| 3 | Ruffles ships non-functional (handshake broken) | LOW/informational | **Fixed (fail-fast)** - `UseRuffles()` now throws `NotSupportedException` at registration time instead of letting a consumer discover the hang later; 2 new tests. |
| 4 | ArrayPool receive-buffer lifetime is an unenforced convention | LOW/informational | **Fixed (docs)** - lifetime contract now documented directly on `RpcDataReceivedEventArgs.Data`. |
| 5 | Stale channel name in `SendViaPooledBuffer` doc comment | INFORMATIONAL | **Fixed (docs)** - comment updated to name the actual channel and cite the decompilation finding. |

**Important correction to Finding 2's suggested fix:** the validator's own suggested fix
(`_peersByEndpoint.TryRemove(new KeyValuePair<...>(endpoint, peer))`, i.e. the built-in
value-checking overload) is **subtly broken** and was caught by writing the regression test
before trusting it: `NetPeer` inherits `IPEndPoint`'s `Equals`/`GetHashCode` (address+port only,
no identity), so the KeyValuePair-based conditional remove - which compares values via
`EqualityComparer<NetPeer>.Default`, i.e. `NetPeer.Equals` - cannot distinguish two different
`NetPeer` instances bound to the *same* endpoint. That's exactly the reused-port reconnect
scenario the fix exists to protect for `_peersByEndpoint`. The actual fix compares by reference
explicitly (`ReferenceEquals`) before an unconditional keyed remove; see
`LiteNetLibTransport.TryRemoveIfCurrent` and `LiteNetLibPeerDictionaryEvictionTests`, which prove
both that the naive KVP-based approach and the plain `TryRemove(key)` approach are wrong, and that
the reference-based fix is correct.

Reviewer: automated adversarial review (opus). Date: 2026-07-09.

Scope: CRITICAL-REVIEW-2026-07 item **D8** ("Transport event loops: polling with `Task.Delay(15)`").
Commits reviewed (most recent D8 commits on `main`):

- `4d280237d` — fix(rpc): make LiteNetLib transport event-driven and allocation-light (D8)
- `e803c31ef` — fix(rpc): make Ruffles transport event-driven, pooled, and actually start (D8)
- `779b56c92` — test(rpc): add N-client connection-churn stress test for both transports

Paths: `src/Rpc/Orleans.Rpc.Transport.LiteNetLib/`, `src/Rpc/Orleans.Rpc.Transport.Ruffles/`,
`test/Rpc/Orleans.Rpc.Tests/TransportStressTests.cs`.

## Method

- Field-by-field concurrency review of every mutable field touched by more than one logical
  thread (LiteNetLib/Ruffles internal receive/logic threads vs. arbitrary caller/send threads).
- Traced the entire ArrayPool receive-buffer lifetime through *every* `DataReceived` subscriber in
  the repo (`RpcServer.OnDataReceived`, `OutsideRpcClient.OnDataReceived`, `RpcConnection` forward,
  and all branches of `PskEncryptedTransport.ProcessReceivedDataAsync`) to validate the
  "safe to return the buffer after the synchronous dispatch" claim.
- Decompiled Ruffles 11.1.9 (`ilspycmd`) to confirm `ReliableFragmentedChannel.CreateOutgoingMessage`
  copies the send payload synchronously (the actual channel used differs from the one the code
  comment names).
- Built `test/Rpc/Orleans.Rpc.Tests` (Release, `DOTNET_ROLL_FORWARD=Major`) and ran the suite,
  including the new stress test, 5+ times; wrote two additional adversarial tests and ran
  everything 6× for flakiness.

## Build & test results

- `dotnet build test/Rpc/Orleans.Rpc.Tests` — succeeded, 0 warnings, 0 errors.
- Committed suite (54 tests + 1 skipped Ruffles): **clean 3/3** full-suite runs.
- Committed `LiteNetLib_Many_Concurrent_Clients...` stress test: **passed 5/5** in isolation.
- Two new adversarial tests (below): **passed 5/5** in isolation.
- Full suite with the two new tests (56 passed + 1 skipped): **clean 6/6** after tuning
  (see "Test-suite interaction" below).
- The Ruffles stress case is `[Fact(Skip=...)]` and did not run (see Finding 3).

## Verdict

The change is fundamentally sound. The NAT-collision fix (endpoint keying), the event-driven
dispatch, and the pooled buffers all behave correctly in the happy path and survive aggressive
concurrency. **One real (low-severity) concurrency defect was found (Finding 1)**, plus one latent
race (Finding 2), a disclosed-but-notable Ruffles limitation (Finding 3), and two
maintainability/informational items (Findings 4–5). No high-severity correctness bug, no allocation
regression, and no unbounded queue was introduced by the transport changes themselves.

Positive confirmations:
- **NAT-collision fix verified.** 12 clients from `127.0.0.1` on distinct ephemeral ports, all alive
  simultaneously, exchanged uniquely-marked payloads with zero cross-talk. A regression to
  address-only keying would have surfaced as a mismatched echo.
- **No allocation regression.** Sends dropped the throwaway `ToArray()` (LiteNetLib now uses the
  `Send(ReadOnlySpan<byte>)` overload; Ruffles rents+copies once into a pooled buffer). Receives
  rent from `ArrayPool<byte>` instead of a fresh `byte[]` per packet. Both are net allocation wins.
- **ArrayPool receive-return is safe for the current subscriber set** (verified exhaustively; see
  Finding 4 for the fragility caveat). Orleans deserialization copies `byte[]` payload fields rather
  than aliasing the input, and the PSK async handshake handlers each copy what they need out of
  `e.Data` *before* their first `await`.
- **Ruffles send-buffer return is safe** even for the fragmented channel: decompilation confirms
  `ReliableFragmentedChannel.CreateOutgoingMessage` `Buffer.BlockCopy`s the payload into pooled
  `HeapMemory` synchronously (both the normal and window-exhausted paths) before `Connection.Send`
  returns.
- **Ruffles shutdown** joins the dispatch thread with a bounded 2s grace before tearing the socket
  down, and the `WaitAny(syncEvent, cancellation)` drain-to-empty pattern has no lost-wakeup
  (the AutoResetEvent stays set if signalled during a drain, forcing a re-drain).

---

## Findings (ranked by severity)

### Finding 1 — [LOW-MEDIUM, real] Client transport `SendAsync` torn read of `volatile _serverPeer` → possible `NullReferenceException`

> **Disposition: FIXED.** Independently re-confirmed real (a textbook check-then-act TOCTOU on a
> mutable shared reference). Applied the suggested snapshot-to-local fix verbatim.
> Reproduced deterministically with a new test,
> `test/Rpc/Orleans.Rpc.Tests/LiteNetLibClientTransportRaceTests.cs`
> (`SendAsync_Never_Throws_NullReferenceException_When_Disconnect_Races_Send`), which doesn't rely
> on real network timing (LiteNetLib's own connect/disconnect scheduling is far too coarse to
> reliably land in the race window) - instead it drives the transport's public
> `INetEventListener` callbacks directly against a real, network-less `NetPeer` (constructed via
> its internal ctor through reflection) racing a tight `SendAsync` loop. **Confirmed failing
> on the pre-fix code every time** (NRE at the exact `_serverPeer.Send(...)` call site, reproduced
> in under 25ms in 5/5 runs), and **passing after the fix** (6/6 full-suite runs, no flakes).

File: `src/Rpc/Orleans.Rpc.Transport.LiteNetLib/LiteNetLibClientTransport.cs`, `SendAsync` (lines ~130-152).

```csharp
if (_serverPeer == null || _serverPeer.ConnectionState != ConnectionState.Connected)   // reads #1 and #2
{
    throw new InvalidOperationException("Not connected to server.");
}
...
_serverPeer.Send(data.Span, deliveryMethod);                                            // read #3
```

`_serverPeer` was made `volatile` in this commit and is written to `null` by `OnPeerDisconnected`
(line ~182), which — because `UnsyncedEvents = true` — now fires on LiteNetLib's own internal
receive/logic thread, concurrently with sends from caller threads. Each of the three accesses above
reloads the volatile field. If a disconnect interleaves between read #1 (sees non-null) and read #2
or #3, the send dereferences `null` and throws `NullReferenceException` instead of the intended
`InvalidOperationException("Not connected to server.")`, or invokes `Send` on a peer that has just
transitioned out of `Connected`.

Failure scenario: a client is mid-send (`grain.Foo()` serializes and calls `SendAsync`) at the exact
moment the server drops the connection or the socket errors; LiteNetLib's thread runs
`OnPeerDisconnected` setting `_serverPeer = null` between the null-check and the `.Send`/`.ConnectionState`
dereference → `NullReferenceException` propagates to the caller instead of a meaningful transport
exception.

Note the irony: before this change (non-volatile field) the JIT was *permitted* to fold the reads
into a single load, which would have avoided the mid-expression null. Making the field `volatile`
fixed cross-thread visibility but simultaneously guaranteed the re-reads that open this check-then-act
tear. The server-side equivalents (`LiteNetLibTransport.SendAsync` and `SendToConnectionAsync`)
already snapshot the peer into a local via `TryGetValue(out var peer)` and are **not** affected — only
the client transport reads the shared field repeatedly.

Suggested fix (not applied): snapshot once into a local.
```csharp
var peer = _serverPeer;
if (peer is null || peer.ConnectionState != ConnectionState.Connected)
    throw new InvalidOperationException("Not connected to server.");
...
peer.Send(data.Span, deliveryMethod);
```

Severity rationale: real and non-disputed, but narrow (only during a send racing an in-flight
disconnect) and the worst case is a wrong exception *type* surfacing to a caller that must already
handle send failures.

### Finding 2 — [LOW, latent] Value-blind eviction of live peer mappings under same-endpoint / reused-id reconnection churn

> **Disposition: FIXED**, with a correction to the suggested fix. Confirmed real by reasoning about
> the dictionary semantics (agreeing with the validator that reproducing the actual LiteNetLib
> event *reordering* end-to-end is impractical - real LiteNetLib sequencing emits
> disconnect-before-reconnect, so the dangerous ordering isn't reachable through the public
> transport API). Rather than accept that as "unproven, therefore reject", per the fix-loop's
> tiebreaker rule this was demonstrated by driving the exact removal primitive
> (`LiteNetLibTransport.TryRemoveIfCurrent`, exposed to the test assembly via a new
> `InternalsVisibleTo`) directly against the dictionary with the race constructed explicitly: old
> peer connects, new peer overwrites the same key (simulating a reused Id/endpoint), then the stale
> disconnect for the old peer arrives. `test/Rpc/Orleans.Rpc.Tests/LiteNetLibPeerDictionaryEvictionTests.cs`
> has three tests: one proving the *fixed* primitive leaves the live mapping alone, one proving it
> still removes a mapping that's genuinely still current, and one (`Unconditional_TryRemove_By_Key_...`)
> that pins down exactly what the **pre-fix** `TryRemove(key)` code did wrong (evicts the live peer).
>
> While writing the first version of the fix using the validator's own suggested approach
> (`TryRemove(new KeyValuePair<...>(key, peer))`), the eviction test **failed** - `NetPeer` inherits
> `IPEndPoint.Equals`/`GetHashCode` (address+port only), so the KeyValuePair-based conditional
> remove, which compares via `EqualityComparer<NetPeer>.Default`, treats two different `NetPeer`
> instances bound to the same endpoint as "equal" - exactly the reused-port case this is supposed to
> guard. Fixed by comparing via `ReferenceEquals` explicitly before an unconditional keyed remove
> (see the `remarks` on `TryRemoveIfCurrent` for the residual, much narrower race this leaves and why
> it's acceptable). All three new tests pass; full suite remains green.

File: `src/Rpc/Orleans.Rpc.Transport.LiteNetLib/LiteNetLibTransport.cs`, `OnPeerDisconnected` (lines ~262-272).

```csharp
_peers.TryRemove(peer.Id, out _);                 // removes by key regardless of current value
_peersByEndpoint.TryRemove(endpoint, out _);      // removes by key regardless of current value
```

Both dictionaries are keyed by data that LiteNetLib can *reuse*: `NetPeer.Id` is allocated from a pool
and reused after a peer is freed, and a client reconnecting from the same source port yields the same
`IPEndPoint`. `OnPeerConnected` overwrites `_peers[id]` / `_peersByEndpoint[endpoint]` with the new
peer. If a new peer's connect event is ever processed before the *old* peer's delayed disconnect
event, the disconnect's unconditional `TryRemove(key)` evicts the **new** (live) peer's mapping.
Subsequent `SendAsync`/`SendToConnectionAsync` to that endpoint/id then fail with "No connected peer".

Failure scenario: rapid disconnect→reconnect from an identical client source port under load, if
LiteNetLib delivers the reconnect before draining the disconnect. Whether this ordering is actually
reachable depends on LiteNetLib's event sequencing (it generally emits disconnect-before-reconnect
for a given endpoint, which would make this unreachable); the aggressive-churn test added below did
not trigger it.

Suggested fix (not applied): use the value-checking overload
`_peersByEndpoint.TryRemove(new KeyValuePair<IPEndPoint, NetPeer>(endpoint, peer))` (and likewise for
`_peers`) so a stale disconnect can never evict a newer mapping.

Severity rationale: defense-in-depth; likely unreachable given LiteNetLib ordering, unproven by
testing, but the current primitive is the wrong one for concurrent overwrite-then-remove.

### Finding 3 — [LOW / informational, disclosed] Ruffles transport ships non-functional for real RPC; the MTU workaround is loopback-only

> **Disposition: FIXED (fail-fast applied).** Confirmed via the existing skip reason on
> `TransportStressTests.Ruffles_Many_Concurrent_Clients_Exchange_Messages_While_Connections_Churn`
> and by re-reading `RufflesTransport`: the handshake is unconditionally `ReliableOrdered` and
> carries a manifest-heavy payload, so this isn't an edge case - every real connection attempt over
> Ruffles hangs today. Implemented the recommendation: `RufflesExtensions.UseRuffles()` (both server
> and client builders) now throws `NotSupportedException` immediately at registration time, with a
> message naming the cause and pointing at `UseLiteNetLib()`. The original registration logic was
> preserved (not deleted) in `RegisterServer`/`RegisterClient` private helpers so restoring it once
> the upstream Ruffles defect is fixed is a one-line change (delete the `throw`, call the helper).
> Verified: no non-test call site depends on `UseRuffles()` succeeding today (Shooter's transport
> switch defaults to `litenetlib` in every `appsettings.json`; the only test reference is inside the
> already-`[Fact(Skip)]`'d Ruffles stress test, so it never executes `UseRuffles()`). Two new tests
> (`test/Rpc/Orleans.Rpc.Tests/RufflesNotSupportedTests.cs`) pin the throw for both builders.

File: `src/Rpc/Orleans.Rpc.Transport.Ruffles/RufflesTransport.cs` (`StartAsync`/`ConnectAsync`
`MinimumMTU = MaximumMTU = 65000`, `ChannelType.ReliableFragmented`); commit `e803c31ef` message;
`TransportStressTests.Ruffles_...` `[Fact(Skip=...)]`.

Two aspects, both disclosed in the commit/test but worth recording:

1. **Handshake cannot complete.** The commit documents that with the MTU raised,
   `ReliableOrderedChannel`'s resend path throws `ArgumentException: Offset and length were out of
   bounds` for large pending messages — a Ruffles 11.1.9 library defect. The RPC handshake is sent
   `ReliableOrdered` (channel 2), so it cannot complete over Ruffles. The transport now *starts*
   (the `RuffleSocket.Start()` fix is genuinely correct and necessary), but a consumer selecting
   `UseRuffles()` gets a transport that cannot finish a handshake, and the code does not fail fast
   to say so.
2. **The MTU workaround only works on loopback.** Pinning `MinimumMTU = MaximumMTU = 65000` makes
   Ruffles emit UDP datagrams up to ~65 KB on the non-fragmented `ReliableOrdered`/`Unreliable`
   channels. Datagrams that large require IP-layer fragmentation and are routinely dropped on real
   networks (path MTU ≈ 1500), and once dropped they depend on the (broken) reliable resend path.
   So even setting the library resend bug aside, ReliableOrdered/Unreliable delivery of anything
   larger than the real path MTU is effectively loopback-only.

Net: Ruffles is a loopback-only, handshake-broken transport after this change. This is transparently
disclosed (commit message + test skip reason), so it is not a hidden regression, and the two
pre-existing bugs it fixes (`Start()` never called; 512-byte MTU) are legitimately D8 territory.
Recommendation: fail fast in `UseRuffles()`/`StartAsync` (or document loudly) that the Ruffles
transport is not currently usable for real RPC, so a consumer does not discover it via a hung
handshake.

### Finding 4 — [LOW / informational] ArrayPool receive-buffer safety rests on an undocumented, unenforced whole-repo invariant

> **Disposition: FIXED (docs).** Applied the first half of the recommendation - documented the
> lifetime contract directly on `RpcDataReceivedEventArgs.Data` in
> `src/Rpc/Orleans.Rpc.Abstractions/Transport/IRpcTransport.cs` (XML `<remarks>` explaining the
> buffer is only valid for the synchronous duration of the event dispatch, and what to do if a
> subscriber needs the data past that). Did **not** implement the second half (making pooling
> conditional/defensive based on subscriber behavior) - that's a larger design change disproportionate
> to a documentation-only finding with no known current violator, and would need its own design pass
> if a genuinely async-capturing subscriber is ever added. No test added (this is a doc-only change;
> there's no behavior to regress-test).

Files: `LiteNetLibTransport.OnNetworkReceive`, `LiteNetLibClientTransport.OnNetworkReceive`,
`RufflesTransport.HandleData`; `RpcDataReceivedEventArgs.Data` in
`src/Rpc/Orleans.Rpc.Abstractions/Transport/IRpcTransport.cs`.

Correctness of returning the rented receive buffer at the end of the synchronous dispatch depends on
*every* `DataReceived` subscriber reading `e.Data` only up to its first real `await`. I verified this
holds for all four current subscribers:
- `RpcServer.OnDataReceived` / `OutsideRpcClient.OnDataReceived`: `DeserializeMessage(e.Data)` runs
  fully before the first `await`, and Orleans copies `byte[]` payload fields rather than aliasing.
- `RpcConnection.OnTransportDataReceived`: synchronous re-raise.
- `PskEncryptedTransport.ProcessReceivedDataAsync`: the hot `MSG_ENCRYPTED` path is fully synchronous
  and re-raises with a *fresh* decrypted array; the async handshake handlers
  (`HandleHelloAsync`/`HandleChallengeAsync`/`HandleResponseAsync`) each read `e.Data` and copy what
  they need (`identity` string, `.Slice(...).ToArray()`) *before* their first `await`, and never
  touch `e.Data` after resuming.

However, `RpcDataReceivedEventArgs.Data` is a by-reference `ReadOnlyMemory<byte>` with nothing at the
type level signalling "valid only for the synchronous duration of the event." A future subscriber
that stashes `e.Data` or reads it after an `await` gets silent buffer corruption — the buffer will
have been returned and possibly re-rented by another receive/send. The commit comments do call the
invariant out (good), but it is enforced only by convention across five files in three assemblies.

Recommendation (not applied): document the lifetime contract on `RpcDataReceivedEventArgs` itself,
or make the pooling conditional/defensive (e.g. only pool when no async-capturing subscriber can
outlive the dispatch). Latent landmine, not a current bug.

### Finding 5 — [INFORMATIONAL] Stale channel name in `RufflesTransport.SendViaPooledBuffer` doc comment

> **Disposition: FIXED (docs).** One-line-scope doc fix applied: the comment now names
> `ReliableFragmented`/`ReliableFragmentedChannel` for the `RpcDeliveryMode.Reliable` path instead of
> the stale `Reliable`/generic `ChannelRouter` reference, and cites the decompilation finding
> directly. No behavior change, no test needed.

File: `src/Rpc/Orleans.Rpc.Transport.Ruffles/RufflesTransport.cs`, `SendViaPooledBuffer` XML comment.

The comment justifies immediate buffer return by citing "every Ruffles channel implementation
(Reliable/Unreliable/ReliableOrdered — see ChannelRouter.CreateOutgoingMessage)" copying
synchronously. But channel index 0 was changed in this same commit from `ChannelType.Reliable` to
`ChannelType.ReliableFragmented`, so the `RpcDeliveryMode.Reliable` path now routes through
`ReliableFragmentedChannel`, which the comment does not name. Decompilation confirms the safety
property still holds (`ReliableFragmentedChannel.CreateOutgoingMessage` `Buffer.BlockCopy`s into
pooled `HeapMemory` synchronously), so this is a documentation nit only.

---

## New adversarial tests added

File: `test/Rpc/Orleans.Rpc.Tests/TransportHardeningBreakTests.cs` (LiteNetLib only, since Ruffles
cannot complete a handshake — Finding 3).

1. `LiteNetLib_Many_Simultaneous_Clients_Same_Ip_Distinct_Ports_Never_Cross_Talk` — 12 clients all
   connected at once from `127.0.0.1` on distinct ephemeral ports, each issuing 20 concurrent echoes
   of uniquely-marked, variably-sized payloads (1 B … 20 KB, straddling `ArrayPool` bucket
   boundaries). Asserts every response exactly equals its own nonce — catches both peer-identity
   collision (address-only keying) and pooled-buffer corruption/truncation. **Passes.**
2. `LiteNetLib_Live_Peers_Survive_Aggressive_Concurrent_Churn` — 4 persistent clients sustaining
   traffic while 6 churn clients repeatedly connect / call / hard-drop (Dispose without graceful
   drain) / reconnect for 6 cycles each, concurrently. Asserts the persistent survivors keep getting
   correct echoes throughout and can complete a fresh call after churn settles — targets Finding 2's
   value-blind eviction and the concurrent peer-dictionary mutation. **Passes** (did not reproduce
   Finding 2, consistent with it being latent/ordering-dependent).

### Test-suite interaction (self-inflicted, resolved)

An initial, heavier version of these tests (16 always-on hosts; persistent clients busy-spinning with
no inter-call delay) intermittently failed the pre-existing, timing-sensitive
`RetryCorrelationTests.Retry_Delivers_The_Retried_Attempts_Own_Response_Not_A_Stale_Earlier_Ones`
(which uses a 300 ms request timeout against a ~600 ms grain) when xUnit ran the two classes in
parallel and my tests saturated the CPU. This was a test-authoring problem, **not** a product bug:
`RetryCorrelationTests` passed 3/3 in isolation, and the committed suite (without my tests) passed
3/3. I tuned the new tests down (12 clients; a 3 ms delay between persistent calls; 6 churn cycles),
after which the full suite ran clean 6/6. Worth remembering: heavy end-to-end concurrency tests can
starve timing-sensitive tests under xUnit's default per-class parallelism.
