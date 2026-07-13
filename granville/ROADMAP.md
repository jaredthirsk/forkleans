# Granville RPC — Roadmap

Goal: take Granville RPC from *successful experiment* to *respectable public alpha* — a library a
.NET game developer can evaluate in an afternoon and trust with a prototype — then keep it in
lockstep with upstream Orleans releases.

Execution guide: [docs/AI-PROMPTING-PLAN-2026-07.md](docs/AI-PROMPTING-PLAN-2026-07.md) — per-item model/effort assignments and session prompts.

Grounding documents:
- [docs/PROJECT-ASSESSMENT-2026-07.md](docs/PROJECT-ASSESSMENT-2026-07.md) — status, viability, audience analysis
- [docs/CRITICAL-REVIEW-2026-07.md](docs/CRITICAL-REVIEW-2026-07.md) — decision-by-decision review (D1–D13, referenced below)

Effort figures are focused solo-developer days with AI assistance; calendar time will stretch with
part-time pacing. Phases are ordered by leverage; within a phase, items are roughly sequenced.

---

## Phase 1 — Core correctness (gating everything else)

*The difference between "experiment" and "library people can trust." Nothing should be published or
pitched before this lands.* **Estimate: 20–30 days** (+4–6 d for 1.9, added 2026-07-09).

| # | Item | Review ref | Est. |
|---|---|---|---|
| 1.1 | **Ship generated invokables over the wire.** Serialize the Orleans `IInvokable` directly; server deserializes, `SetTarget`, `Invoke()`. Delete method-ID computation, hash fallback, argument-extraction reflection workaround, custom `0xFF` framing. Add interface-manifest hash check at handshake (fail loudly on contract mismatch). | D1, D2 | 5–8 d |
| 1.2 | **Wire `[RpcMethod(DeliveryMode)]` through to transports** (per-send channel selection in LiteNetLib/Ruffles). Audit all options (`MaxConcurrentRequests`, retry settings, …): implement or delete. | D3 | 3–4 d |
| 1.2b | **Deferred WP-B follow-ups** (from the WP-B-1/WP-B-2 reviews). *Test coverage:* `RpcTransportOptions.MaxPacketSize` outbound guard on both transports; `RpcClientOptions.ConnectionTimeoutMs` actually bounding `ConnectToServerAsync`; `ReliableRetryCount`/`ReliableRetryTimeoutMs` reaching Ruffles' `SocketConfig` at runtime; non-timeout failures (deserialization, authorization) never being retried. *Behavior:* decide whether `RpcConnection`'s outer catch should emit a **second** `RpcResponse` for a request whose success-path send already threw (WP-B-2 finding N5) — reachable via the `MaxPacketSize` guard, and now guaranteed to arrive since responses went `ReliableOrdered`; the client completes on whichever lands first and logs the other as unknown. Either suppress the second send when a response was already dispatched, or keep it deliberately and assert the client's handling. ~~Also: rework `RetryCorrelationTests`' timing when 1.5's per-activation gate lands~~ (done with 1.5: `RetryProbeGrain` is now `[Reentrant]`, per the D5 note in that test's doc comment). | D3, D5 | 1 d |
| 1.3 | **Reconnection.** ✅ **Done (framework side)** — openspec `add-client-reconnection`: per-server state machine (`Connecting/Connected/Reconnecting/Failed/Closed`) with `ConnectionStateChanged` on `IRpcClient`; auto-reconnect with exponential backoff + jitter (`RpcClientOptions.Reconnection`, on by default; initial connects still fail fast); in-flight and reconnecting-window requests fail fast with typed `RpcConnectionLostException` (never auto-retried); async-enumerable streams fault instead of hanging; zone mappings + manifest retained while `Reconnecting` so zone-targeted requests aren't misrouted; `LiteNetLibOptions.DisconnectTimeoutMs` for silent-loss detection. Re-registration semantics: app re-subscribes on `Connected(IsReconnection=true)` — transparent observer replay is impossible today (observers don't work over RPC at all: `CreateObjectReference(IGrainObserver)` throws, and the client ignores server-initiated calls). Tests: `ReconnectionTests` (server kill/restart mid-traffic) + `UdpDropReconnectionTests` (blackhole via in-test UDP proxy) + `ReconnectionAdversarialTests`/`ReconnectionPolicyUnitTests` (validation-1 fix pass: half-open-peer attempt bounding, loss-during-attempt, cleanup-before-`Failed`-event, stop mid-attempt, option validation, stale-zone pruning). Docs: `src/Rpc/docs/CONNECTION-RESILIENCE.md`. **Remaining:** 1.3b follow-ups (below) + Phase 4: delete the Shooter's hand-rolled layer (deletable list in the openspec proposal). Actual: ~1 d + fix pass. | D4 | ~~4–6 d~~ 1 d |
| 1.3b | **Deferred WP-D follow-ups** (from the WP-D validation-1 review; the H/M/L defects it confirmed were fixed in the same pass). *API design:* a public recovery path after `Failed` — today the only APIs on `IRpcClient` are the event and state accessors, so once `MaxAttempts` is exhausted (or a server comes back on a **different endpoint**) the app's only recourse is rebuilding the host; expose a `ReconnectAsync(serverId[, endpoint])`-shaped entry point or document `MaxAttempts = -1` as the intended long-outage strategy (finding M5). *API design:* a monotonic connection generation on `RpcConnectionStateChangedEventArgs` and `IRpcClient`, so a re-registration issued from `Connected(IsReconnection)` can be recognized as stale when a second loss+reconnect overlaps it (finding M6); observer work in 1.9 will want this too — the validation-2 fix pass fixed the event-order inversion at the source (per-server ordered delivery, V2-3), but the generation counter remains the subscriber-side staleness signal. *Test coverage:* initial `Connecting` lifecycle event; contract-mismatch on reconnect (implemented, never exercised); "reconnection never engages for initial connects"; jitter decorrelation under an N-client reconnect storm; ~~multi-server zone retention end-to-end~~ (closed by validation-2's `ZoneRetentionTests`, which also drove the V2-1 fix: zone-targeted requests for an unmapped zone now fail with `RpcZoneUnavailableException` instead of silently landing on another zone's server). | D4 | 1–2 d |
| 1.4 | **Transport hardening.** Event-driven receive (drop the 15 ms poll sleep), pooled buffers end-to-end, thread-safe peer state, peers keyed by full endpoint (NAT fix), remove per-call debug logging from hot paths. | D8 | 4–6 d |
| 1.4b | **Ruffles transport: revive or drop.** `UseRuffles()` fail-fasts (`NotSupportedException`) since WP-C: Ruffles v11.1.9's `ReliableOrderedChannel` resend path throws on large messages and the library has no ordered+fragmented channel, so the RPC handshake (tens of KB) can never complete off-loopback. Upstream (MidLevel/Ruffles) is abandoned — last commit/release March 2023 — so a fix means maintaining our own fork (MIT) and implementing a new fragmented-ordered channel type, a feature not a patch. Do this only if a concrete need appears (LiteNetLib licensing/perf ceiling, transport redundancy); otherwise delete the Ruffles transport project. Re-enable the skipped Ruffles case in `TransportStressTests` when resolved. Also address WP-C-2's non-blocking note: pre-existing torn read of `_netManager` in `LiteNetLibTransport`'s client-mode send path (same class as WP-C-1 finding 1). | D8 | 3–5 d (fork path) / 0.5 d (delete) |
| 1.5 | **Per-activation turn-based execution** + lifecycle + idle eviction. ✅ **Done** — openspec `add-activation-semantics`: requests to one activation execute one turn at a time via a task-chained work queue in `SimpleRpcGrainContext` (no scheduler port); `[Reentrant]` (class) and `[AlwaysInterleave]` (method) opt out — opted-out calls run *genuinely concurrently*, unlike Orleans' single-threaded interleaving (documented divergence); `OnActivateAsync` completes before the first turn (single-flight, failed activations not cached) and `OnDeactivateAsync` runs after in-flight turns drain, on idle collection / `DeactivateOnIdle` / shutdown; at most one live activation per grain id (successor waits for predecessor's deactivation); idle collection via `RpcServerOptions.ActivationCollectionAge`/`Quantum` (Orleans-mirroring 15 min/1 min defaults, `Zero`/Infinite disables) with `DeactivationTimeout` (2 s) bounding the shutdown wait and signalling the `OnDeactivateAsync` token — neither in-flight turns nor the hook are ever abandoned (validation-1 F1 + validation-2 V2-1 fixes), so stuck work can't block shutdown yet can never be overlapped by a successor activation. New `RpcGrainRuntime` (no thread-static scheduler checks) makes `DeactivateOnIdle`/`GrainFactory` work from grain code and replaced the reflection `GrainContext` hack with Orleans' own `RuntimeContext` mechanism. Tests: `ActivationSemanticsTests` (11: overlap/rendezvous/poisoned-queue/lifecycle/eviction/handoff/shutdown); `RetryProbeGrain` now explicitly `[Reentrant]` per the 1.2b D5 note. Docs: `src/Rpc/docs/ACTIVATION-SEMANTICS.md`. Actual: ~1 d. | D5 | ~~4–6 d~~ 1 d |
| 1.6 | **De-Shooter the framework.** `IZoneProvider` abstraction for handshake zone metadata; remove all `Shooter.*` references from `/src/Rpc/`; fix multiplexer sync-over-async. | D6 | 2–3 d |
| 1.7 | **Tests for all of the above.** Dispatch stability across interface changes, reconnect under forced drops, delivery-mode routing, concurrency gate, packet-loss integration run. Target: the test suite becomes the contract. | — | included per-item + 3 d |
| 1.8 | **`IAsyncEnumerable` streaming path: rework and wire up.** ✅ **Done 2026-07-12** — openspec `rework-async-enumerable-streaming`: instead of reviving the push protocol, streams now ride **Orleans' own pull-based enumeration over the existing unary invokable dispatch** — the generated `AsyncEnumerableRequest<T>` *is* the serialized invokable (method identity, no ordinal), and the server implements the public `IAsyncEnumerableGrainExtension` from scratch (`RpcAsyncEnumerableGrainExtension`, public APIs only — also deleted `RpcInterfaceMethodMap`, the last `InterfaceToImplementationMappingCache` remnant). Batching + real pull backpressure (`WithBatchSize`), bounded long-poll heartbeats (`RpcServerOptions.AsyncEnumerableMoveNextTime`), orphan expiry (`AsyncEnumerableExpirationTime`), teardown-on-dispose/cancel verified server-side, enumerators disposed at deactivation ([AlwaysInterleave] polls count as activity for idle eviction; producer runs concurrently with serial turns — documented divergence), stream starts authorized against the *streamed* method, and the fault-on-loss requirement restored to `rpc-client-resilience` (streams fault via their polls; the separate stream registry, WP-D L4's arbitrary-connection cancel, and the `CreateStream` race were deleted rather than fixed). Deleted wholesale: push messages (wire bytes 6–8 reserved), ordinal dispatch, `0x00` framing, `RpcAsyncEnumerableManager`, `SendRequestAsync(RpcMessage)`, `SupportsAsyncEnumerable`, and the `VoidTaskResultCodec` `IFieldCodec<object>` "safety net" (it silently nulled every polymorphic `object` field). Tests: `StreamingTests` (11: order/empty/payloads, typed fault, concurrent streams, batch backpressure, heartbeats, break/`WithCancellation` server-side teardown, deactivation abort, server-kill prompt fault, keep-alive + orphan expiry, stream authorization). Docs: `src/Rpc/docs/ASYNC-ENUMERABLE-STREAMING.md`. Actual: ~1 d. | D1 | ~~2–3 d~~ 1 d |
| 1.9 | **Observer support (`IGrainObserver`) over RPC.** ✅ **Done 2026-07-12** — protocol v3 carries typed observer-reference surrogates, connection-scoped registrations, and one-way server→client generated invokables over the existing UDP connection. Client object references use Orleans-shaped `sys.client/<client>+<scope>` ids, weak local ownership, exact id/interface/invokable validation, bounded sequential per-observer queues, loud rejection, and reliable deregistration; disconnect atomically removes server routes. `[RpcMethod]` selects callback delivery mode without holding WP1.5 grain turns. Reconnect handshakes transparently replay live address registrations when server subscription state survives; applications still re-`Subscribe` after lost server/activation state. Stock Orleans coexistence remains keyed (`"rpc"`) and ordinary Orleans serializer binding stays unkeyed. Tests cover push/order, unsubscribe/delete, two clients, dead cleanup, forged ids, reconnect, overload/exceptions/modes, validation, and stock-Orleans DI coexistence. Docs: `src/Rpc/docs/OBSERVERS.md`. | D4, D5 | ~~4–6 d~~ <1 d |

## Phase 2 — Fork exit + Orleans 10.2.x bump

*Do after 1.1 and 1.8 — generated-invokable dispatch and the streaming rework shrink the
internal-API surface before the exit restructures it.* **Estimate: 10–17 days.**

| # | Item | Review ref | Est. |
|---|---|---|---|
| 2.1 | **Spike: `[UnsafeAccessor]`/`[UnsafeAccessorType]` against stock `Microsoft.Orleans.*`.** ✅ **Done 2026-07-11** (WP-G) — verdict **GO**, sanity-checked: ~80% of the internal surface (implementing internal interfaces / subclassing internal classes / copied DI blocks) must be *restructured onto public APIs* — no accessor can ever cover it, and every case can be reimplemented over public types; ~20% is genuine internal-member access, all probe-verified reachable. Irreducible remainder ≈ `RuntimeContext` via `[UnsafeAccessorType]` (**net10-only**; probe-verified against 9.1.2 and 10.2.1, whose internal surfaces match). Deliverables: `docs/FORK-EXIT-SPIKE.md` + probe at `test/fork-exit-spike/` (doubles as the 2.3 per-release canary). | D10 | ~~2–3 d~~ done |
| 2.1b | **Fork exit: de-internalize Orleans access** (WP-R, `change-id: exit-orleans-fork`). ✅ **Done 2026-07-11 (implementation; WP-R validation rounds pending)** — `src/Rpc`+`test/Rpc` build and pass (126/1 skipped, both flavors; 2 pre-existing env-timing reconnection failures unchanged) against **stock `Microsoft.Orleans.*` 9.1.2 from nuget.org**, net10.0-only, zero IVT: P1 surface reimplemented on public APIs (`RpcGrainFactory : IGrainFactory`, proxy lookup from `TypeManifestOptions.InterfaceProxies`, standalone `RpcManifestProvider` + own property providers; `IRuntimeClient`/`IInternalClusterClient` impls deleted); all ~20 internal DI registrations deleted/replaced (disposition table in the change's `design.md`); `InterfaceToImplementationMappingCache`/`AsyncEnumerable<T>` replaced with own types; irreducible remainder = `RuntimeContext` via `OrleansInternals` (`[UnsafeAccessorType]`) with loud startup self-check. Fork pipeline retained behind `-p:UseGranvilleOrleans=true` (`GRANVILLE_ORLEANS` accessor strings) until 3.3. ⚠️ for WP-K: rebuilding `Granville.Rpc.*` packages now yields net10.0-only assets (**both** flavors — the TFM is unconditional) — bump the revision and the Shooter TFM (net9.0) when repointing, and drop the stock flavor's `-stock` package suffix when the fork flavor is deleted; since the validation-2 fix pass this is *enforced*, not just noted: `granville/scripts/check-sample-tfm.ps1` fail-fasts `build-granville-rpc-packages.ps1`/`build-all-granville.ps1` before they can delete the feed while a `Granville.Rpc`-consuming sample targets below net10.0 (WP-K retires the guard), and the obligations are in WP-K's prompt body. **Validation-1 fix pass done 2026-07-11**: all High/Medium findings closed — reference binding is explicit via a keyed (`"rpc"`) `GrainReferenceActivator` (the `"Rpc"`-in-the-name contract is gone; coexistence is keyed-DI-boundary only), `GrainCancellationToken` is explicitly unsupported with a clear error (BREAKING; noted for WP-P), stock-flavor packs carry `-stock` so the two flavors can't collide, server references carry manifest `[Version]`/`Unordered`, and a proxy-less typed reference fails actionably; F9–F11 recorded in `reviews/validation-1.md`. **Validation-2 (2026-07-11) verified all 11 dispositions + both gates green; its fix pass (2026-07-12, `reviews/validation-2.md`) closed G1 (sample-TFM fail-fast guard) and the G2–G4 doc/prompt corrections.** Actual: ~1 d + 2 fix passes. | D10, D11 | ~~6–9 d~~ 1 d |
| 2.2 | Orleans **10.2.x** bump as a **dependency upgrade**. ✅ **Done 2026-07-12** — stock `Microsoft.Orleans.*` packages are pinned once at **10.2.1** for `src/Rpc`, `test/Rpc`, and the fork-exit canary; no upstream remote/tag/merge. Granville version reset to `10.2.1.1`. Orleans 10 public-surface adaptations: `IGrainFactory` `IdSpan` overloads, non-generic `ITargetHolder` access, and cancellation-aware async-enumerable extension overloads; the full suite found no ArcBuffer/codec regression or fallback need. Runtime canary: all bindings pass. Tests: RPC **194 passed / 1 skipped**, Security **12 passed**, and the executable client/server harness passes; keyed-DI coexistence remains covered. Actual: <1 d. | D12 | ~~2–5 d~~ <1 d |
| 2.3 | **Per-release sync routine.** ✅ **Done 2026-07-12** — `granville/scripts/sync-upstream.ps1` updates/validates the stock pin and Granville version, refuses `main`, runs the runtime canary, builds eight supported `test/Rpc` projects, verifies every scoped Orleans asset is exact (119 entries at 10.2.1), and runs both xUnit projects plus the executable integration harness; it deliberately stops before commit/tag/push. Checklist: `docs/ORLEANS-RELEASE-SYNC-CHECKLIST.md`; the legacy fork-merge procedure now points RPC maintainers to it. Actual: <1 d. | D12 | ~~1–2 d~~ <1 d |
| 2.4 | DI coexistence cleanup: keyed-only when Orleans present, explicit standalone mode, fail-fast diagnostic. | D7 | 2–3 d |

## Phase 3 — First contact & packaging

*Make the project evaluable in an afternoon.* **Estimate: 10–15 days.**

| # | Item | Review ref | Est. |
|---|---|---|---|
| 3.1 | **`HelloRpc` minimal sample** (<300 LOC server+client: reliable call, unreliable stream, observer callback) as the front-door sample. | D13 | 2 d |
| 3.2 | **One-command bootstrap** (`build + local feed + run sample`); tolerant package pins (`x.y.z.*`) so a fresh clone builds. | D11, D13 | 2–3 d |
| 3.3 | Build-machinery consolidation to ≤6 canonical scripts — with the fork exit (2.1b) landed this is mostly *deletion*: rename machinery, shims, compatibility redirects, sample repointing to stock packages; archive `Fix-*.ps1` era; remove or modernize the stale `test/Rpc` `Forkleans.*` Debug/Diagnostic/Simple utilities. | D11 | 3–5 d |
| 3.4 | **Publish alpha to nuget.org** (`Granville.Rpc.*`; shims only if still forked), honest README: what is/isn't Orleans semantics, alpha caveats. | — | 2 d |
| 3.5 | Docs curation: promote `Differences-from-Orleans.md` to first-class; move bug-diary docs to `historical/`; refresh sample READMEs (".NET 9", Blazor Server, RPC-not-HTTP). | D5, D13 | 2–3 d |

## Phase 4 — Shooter stabilization (parallelizable, partially optional for alpha)

**Estimate: 10–20 days.**

- Fix the critical open issues (client hang, zone-transition deadlock, SignalR drops) — many should
  shrink once Phase 1.3/1.4 land in the framework (`samples/Rpc/issues/`).
- Decompose `GranvilleRpcGameClientService.cs` (4,285 LOC): reconnect/zone logic moves into the
  framework or a reusable `Granville.Rpc.Client.GameHelpers` layer; what remains is game code.
- Multi-browser support (issue 005) if the Shooter is to be a public-facing demo.
- Get one reliably-green automated test run (unit + smoke integration) in CI.

## Phase 5 — Security hardening + upstream pitch + launch

**Estimate: 8–12 days plus elapsed community time.**

- Fix PSK pass-through downgrade (enforced encryption when configured; explicit opt-in for mixed
  mode); add server authentication (D9). *Before* inviting security-minded reviewers.
- **Upstream pitch:** an issue/discussion on dotnet/orleans proposing a supported extensibility SPI
  for alternate transports/dispatchers, with the concrete internal-API inventory (see
  CRITICAL-REVIEW D10 and the fork-machinery analysis), the published alpha as motivating case, and
  an offer to maintain the RPC layer as a community package. Framed transport-neutral, not
  Granville-specific. If 2.1 (UnsafeAccessor) succeeded, the pitch becomes "bless this surface"
  rather than "grant us access" — much easier.
- Launch: announce on Orleans Discord, r/dotnet, gamedev .NET circles; label good-first-issues.

---

## Orleans feature-parity backlog (post-alpha candidates)

*Which Orleans features Granville RPC could — or deliberately won't — support. Seeded 2026-07-11;
add an entry whenever a parity gap is discovered (e.g. in fork-exit/validation reviews) rather
than losing it in a review file.*

| # | Feature | Verdict | Notes | Est. |
|---|---|---|---|---|
| P.1 | **Grain-call cancellation over RPC.** | **Viable — as a native mechanism, not a bridge.** | The fork-exit change made `GrainCancellationToken` explicitly unsupported with a clear error (see `openspec/changes/exit-orleans-fork/design.md`): bridging the internal `IGrainCancellationTokenRuntime` would restore only *serialization* — propagation runs over Orleans' `ICancellationSourcesExtension` grain-extension messaging, which doesn't exist over RPC transports, so a bridged token could never cancel anything (a silent trap; fork-era "support" was fake). The supportable path: plain `CancellationToken` parameters on grain methods (Orleans' own modern direction), propagated by a native RPC cancel control message correlated to the in-flight request id, wired server-side into the invokable's token and honoring 1.5 turn semantics (cancel signals a running turn; it doesn't abort it). *(Updated by 1.8, 2026-07-12: streams need no cancel control message — the pull model tears down via a regular `DisposeAsync` unary call, and `RpcAsyncEnumerableCancel` was deleted with the push protocol. P.1 designs its message fresh; wire message-type bytes 6–8 are reserved, so it can take byte 9. See `rework-async-enumerable-streaming` design.md D-3.)* | 2–4 d |
| P.2 | *(add parity gaps here as they surface: Orleans streams, reminders/timers, transactions, grain persistence, etc. — with an honest viable / not-viable / not-wanted verdict and why)* | — | — | — |

## Total time commitment (honest numbers)

- **To a respectable public alpha (Phases 1–3 + security fix):** ~50–75 focused days.
  Full-time: ~2.5–3.5 months. Half-time: ~5–7 months.
- **Shooter fully stabilized as flagship demo (Phase 4):** +2–4 weeks, parallelizable.
- **Steady state after the 10.2 bump:** tracking each Orleans stable release ≈ 1–2 days if the
  UnsafeAccessor/SPI exit lands (normal dependency bump), ≈ 1–2 weeks per release while still a
  rebuild-fork. This delta is the strongest argument for prioritizing the fork-exit spike (2.1).

## Sequencing rationale

Phase 1 before anything public: every early evaluator lost to a misrouted call or a dead connection
is unrecoverable. Phase 2 immediately after: "tracks current Orleans" is table stakes for the
audience, and 2.1 may delete most of Phase 3.3's work. The upstream pitch goes last: it should arrive
backed by a published, hardened library — maintainers judge the code that exists, not the code
promised.

---

*Seeded 2026-07-08 from the July 2026 assessment and critical review. Update as phases complete;
keep estimates honest by recording actuals next to them.*
