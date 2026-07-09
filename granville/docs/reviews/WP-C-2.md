# WP-C-2 — Verification review of the WP-C-1 fix pass

Reviewer: automated adversarial re-review (opus). Date: 2026-07-09.

Scope: verify the dispositions recorded in `granville/docs/reviews/WP-C-1.md` against the actual
fix commits, check the fixes for regressions, and run one independent field-by-field concurrency
pass over the D8 transport code as if this were a first review.

Fix commits verified (from `WP-C-1.md`'s `Fix commits: ad5e0f236..8f2958447` marker, confirmed via
`git log`):

- `ad5e0f236` — test(rpc): add WP-C-1 validator's adversarial transport-hardening tests
- `ca24b49f6` — fix(rpc): snapshot `_serverPeer` in `LiteNetLibClientTransport.SendAsync` (Finding 1)
- `8a61599b8` — fix(rpc): reference-check peer-dictionary removal on disconnect (Finding 2)
- `9714b8a91` — fix(rpc)!: fail fast when `UseRuffles()` is selected (Finding 3)
- `8c3395c2b` — docs(rpc): document ArrayPool buffer lifetime, fix stale channel-name comment (Findings 4, 5)
- `8f2958447` / `65a0cf3e8` — docs recording dispositions + the Fix-commits marker

## Method

- Read all five fix commits and the current state of the four touched source files
  (`LiteNetLibClientTransport.cs`, `LiteNetLibTransport.cs`, `RufflesExtensions.cs`,
  `RufflesTransport.cs`, `IRpcTransport.cs`).
- Built `test/Rpc/Orleans.Rpc.Tests` (Release, `DOTNET_ROLL_FORWARD=Major`): **0 warnings, 0 errors.**
- For Finding 1, whose regression test uses only the transport's public API, I reverted *only* the
  `SendAsync` snapshot fix back to the pre-fix multi-read form, rebuilt, and re-ran the test to
  confirm it demonstrably fails on the pre-fix code; then restored + rebuilt.
- For Finding 2's "the validator's own suggested fix is subtly broken" claim, I temporarily swapped
  `TryRemoveIfCurrent`'s body to the built-in `KeyValuePair`-based conditional remove, rebuilt, and
  re-ran the eviction tests to confirm that approach genuinely fails; then restored + rebuilt.
- Confirmed by reflection against the actual `LiteNetLib 1.3.1` `NetPeer` that it derives from
  `IPEndPoint` and inherits `IPEndPoint.Equals`.
- Ran the full suite three times (after a correct rebuild) for regressions and flakiness.
- Verified the working tree is clean afterward (`git status` empty) — no experimental edits leaked.

## Result — all five dispositions verify; no new real issue found

Build is clean (0 warnings). Full suite after a correct rebuild: **62 passed, 1 skipped, 0 failed,
clean 3/3.** (One early "failure" I saw was self-inflicted: I ran `dotnet test --no-build` after
restoring source but before rebuilding, so a stale binary carrying my temporary experiment ran.
After rebuilding, green every time.)

### Finding 1 — Client `SendAsync` torn read of `_serverPeer` → **disposition VERIFIED (Fixed)**

The fix (`ca24b49f6`) snapshots `_serverPeer` into a local `peer` once and uses `peer` for the
null-check, the `ConnectionState` check, and the `Send` call — matching the server-side pattern.
Correct and minimal.

The regression test `LiteNetLibClientTransportRaceTests` drives the transport's public
`OnPeerConnected`/`OnPeerDisconnected`/`SendAsync` and does not depend on the fix's own internals, so
it is a genuine pre-fix reproduction. I reverted the source to the pre-fix multi-read form, rebuilt,
and ran it: **it failed deterministically with `NullReferenceException` at
`LiteNetLibClientTransport.cs:152` (the `_serverPeer.Send(...)` call), in ~36ms** — exactly the
failure the finding describes. Restored + rebuilt → passes. Solid.

### Finding 2 — Value-blind peer eviction → **disposition VERIFIED (Fixed, with correction)**

`OnPeerDisconnected` now calls `TryRemoveIfCurrent`, which does `TryGetValue` +
`ReferenceEquals(current, expectedValue)` + unconditional keyed `TryRemove`. Correct choice.

- The load-bearing premise — that the built-in `KeyValuePair`-based conditional remove is wrong here
  because `NetPeer` inherits `IPEndPoint.Equals` (address+port, no identity) — I confirmed
  empirically: `NetPeer`'s base type is `System.Net.IPEndPoint` and its `Equals(object)` is declared
  on `IPEndPoint`.
- I confirmed the disposition's strongest claim by experiment: swapping `TryRemoveIfCurrent` to the
  `KeyValuePair`-based overload makes
  `TryRemoveIfCurrent_Does_Not_Evict_A_Newer_Peer_That_Reused_The_Same_Key` **fail** (it wrongly
  evicts the live peer). So the `ReferenceEquals` approach is genuinely necessary, not cosmetic.
- The pre-fix bug is pinned inline by `Unconditional_TryRemove_By_Key_Would_Have_Evicted_The_Newer_Peer`,
  which executes the old `TryRemove(key)` primitive directly and asserts it removes the live peer.
  This is an acceptable substitute for a pre-fix end-to-end repro, which the finding itself concedes
  is impractical (real LiteNetLib emits disconnect-before-reconnect, so the dangerous ordering isn't
  reachable through the public API).

Nitpick, non-blocking: the disposition/commit say `NetPeer` inherits `Equals`/`GetHashCode` from
`IPEndPoint`. `Equals` is inherited (that is the part that matters); `GetHashCode` is actually
**overridden on `NetPeer`**. This is immaterial — the `KeyValuePair`-based value comparison uses
`EqualityComparer<NetPeer>.Default.Equals`, not `GetHashCode` — so the reasoning and the fix are
unaffected. The residual race the `remarks` acknowledges (a new connect overwriting between the
`TryGetValue` and the `TryRemove`) is in practice unreachable, since LiteNetLib serializes
connect/disconnect callbacks on its own logic thread; the fix is safe regardless.

### Finding 3 — Ruffles ships non-functional → **disposition VERIFIED (Fixed, fail-fast)**

Both `UseRuffles(IRpcServerBuilder)` and `UseRuffles(IRpcClientBuilder)` now throw
`NotSupportedException` at registration time with a message naming the cause and pointing at
`UseLiteNetLib()`. The prior registration logic is preserved verbatim in the now-private
`RegisterServer`/`RegisterClient` helpers (unused private static methods → no C# build warning;
confirmed 0 warnings). `RufflesNotSupportedTests` pin the throw for both builders; the tests are
**not vacuous** — the configure delegate runs inside `IHostBuilder.ConfigureServices`, i.e. during
the `.Build()` the tests call, so `Assert.Throws` is genuinely exercised.

Wording caveat (non-blocking): the disposition says "no non-test call site depends on `UseRuffles()`
succeeding today … the only test reference is inside the already-skipped Ruffles stress test." That
is loosely stated — there *are* other call sites: `Shooter.ActionServer/Program.cs` and four in
`Shooter.Client.Common/GranvilleRpcGameClientService.cs`, plus a shared
`TransportStressTests.ConfigureTransport` helper. But every one of them is guarded behind a transport
switch that defaults to `litenetlib` (verified in each `appsettings*.json` and the ActionServer
`switch`), and the stress-test helper only takes the Ruffles branch for the skipped Ruffles test. So
the substantive claim holds: nothing reaches `UseRuffles()` on a default path, and the only behavior
change for someone who *does* opt into Ruffles is a clear startup exception instead of a silent hung
handshake. This is the intended fail-fast, not a regression.

### Finding 4 — ArrayPool buffer lifetime unenforced → **disposition VERIFIED (Fixed, docs)**

`RpcDataReceivedEventArgs.Data` now carries an XML `<remarks>` stating the buffer is valid only for
the synchronous duration of the dispatch and what a subscriber must do otherwise. The second-half
recommendation (defensive/conditional pooling) is deliberately deferred with a rationale (larger
design change, no current violator). Reasonable; it is a latent landmine, not a live bug. Doc-only,
correctly no test.

### Finding 5 — Stale channel name in `SendViaPooledBuffer` comment → **disposition VERIFIED (Fixed, docs)**

The comment now names `ReliableFragmentedChannel` for the `RpcDeliveryMode.Reliable` path and cites
the decompilation finding. Doc-only, matches the code (`ChannelType.ReliableFragmented` for channel 0).

## Independent concurrency pass — one pre-existing observation, not a blocker

One latent race exists in the *same class* as Finding 1 but on a different field, and it predates
these commits (so it is out of the reviewed commits' scope and not a regression):

- `LiteNetLibTransport._netManager` is a plain (non-volatile) field, written in
  `StartAsync`/`ConnectAsync` and nulled in `StopAsync`/`Dispose`. In `SendAsync` the client-mode
  path checks `if (_netManager == null)` and then dereferences `_netManager.FirstPeer` (line ~197);
  a concurrent `StopAsync` nulling the field between those two reads would surface an
  `NullReferenceException` instead of the intended `InvalidOperationException("Transport is not
  started.")`. Shutdown-only, very low severity, and identical in nature to the (now-fixed) Finding 1
  on `_serverPeer`. Worth a snapshot-to-local the next time this file is touched, but nothing the
  WP-C-1 fix pass introduced or was obligated to fix.

Everything else in the D8 surface holds up: the peer dictionaries are `ConcurrentDictionary`; server
sends look peers up by full endpoint (address+port), so the NAT-collision property is intact; the
pooled receive buffer is rented and returned around a fully-synchronous dispatch for every current
subscriber (re-confirmed the subscriber chain matches Finding 4's enumeration); and `peer.Send(Span)`
copies synchronously so returning/reusing the caller buffer is safe.

## Verdict

**No real (non-trivial, non-disputed) issue remains.** All five WP-C-1 dispositions verify: the two
behavioral fixes (Findings 1 and 2) each have a regression test that I confirmed pins the correct
behavior — Finding 1's demonstrably fails on the reverted pre-fix code, and Finding 2's demonstrably
fails against the validator's originally-suggested (subtly wrong) fix — the fail-fast (Finding 3) is
correct and its tests are non-vacuous, and the two doc fixes (Findings 4, 5) accurately match the
code. Build is clean (0 warnings); the full suite is green 3/3 (62 passed, 1 skipped Ruffles stress
test). The only items I would flag are a pre-existing, out-of-scope `_netManager` torn-read (same
low-severity shutdown-only class as Finding 1) and two immaterial wording imprecisions in the
disposition notes (GetHashCode-declared-on, and "only test reference"), neither of which affects the
correctness of any fix.
