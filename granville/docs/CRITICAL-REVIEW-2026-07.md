# Granville RPC — Critical Architecture Review (July 2026)

A decision-by-decision review of the fork: which architectural choices were right, which were wrong
turns, and what to do about each. Companion to [PROJECT-ASSESSMENT-2026-07.md](PROJECT-ASSESSMENT-2026-07.md)
(status and viability) and [/granville/ROADMAP.md](../ROADMAP.md) (the prioritized work plan derived
from this review).

Verdict scale: ✅ right call · ⚠️ right idea, incomplete/mis-executed · ❌ wrong turn, replace.

---

## D1. ❌→⚠️ Method dispatch: custom ordinal method IDs instead of Orleans' generated invokables

**The decision.** RPC requests carry `MethodId = index of the method in the alphabetically-sorted
interface method list`, computed independently on client (`RpcGrainReferenceRuntime.GetMethodId`) and
server (`RpcConnection.InvokeGrainMethodAsync`). Arguments are extracted from the proxy's invokable,
re-serialized into a custom envelope, and the server dispatches via `MethodInfo.Invoke`.

**Why it's a wrong turn.** Any interface change (add/rename/overload a method) silently renumbers
every method that sorts after it — a wire-protocol break with no error, just misrouted calls. The
client-side ID computation scans **all loaded assemblies** per cold call and falls back to
`Math.Abs(methodName.GetHashCode()) % 100` on failure, which can collide. The server's reflection
dispatch and the `GetArgument`-null reflection workaround are downstream symptoms of the same choice.

**The kicker: the right mechanism is already in hand.** The client intercepts calls at
`InvokeMethodAsync(GrainReference, IInvokable request)` — the `request` *is* Orleans' code-generated,
`[GenerateSerializer]`-annotated invokable, carrying the method identity and typed argument fields.
Orleans itself serializes these objects over its wire. Granville should serialize the `IInvokable`
directly; the server deserializes it, calls `SetTarget(activation)`, and `await request.Invoke()`.

**What this deletes:** `GetMethodId` and the assembly scan; the hash fallback; `GetMethodArguments`
and its reflection workaround; the custom per-argument framing (see D2); `MethodId`/`ReturnTypeName`
fields on `RpcRequest`; the server's `MethodInfo.Invoke` and Task-unwrapping code. It also delivers
type-safe dispatch, correct overload handling, and inherits Orleans' versioning affordances.

**Fix:** replace the request payload with the serialized invokable; add a manifest/interface-hash
check at handshake so mismatched contract assemblies fail loudly instead of misrouting. This is the
single highest-leverage change in the codebase.

## D2. ⚠️ Custom wire framing and per-argument isolated serializer sessions

**The decision.** Arguments serialize with a fresh `SerializerSession` each, into a hand-rolled
envelope (`0xFF` marker, big-endian length-prefixed segments); results use a `0x00`-marked Orleans
binary payload.

**Verdict.** The *insight* is right — Orleans' reference-tracking sessions assume a shared runtime,
and independent client/server runtimes need value-oriented serialization. The *mechanism* overshot:
once the whole invokable is serialized as one object (D1), a single fresh session per message gives
the same isolation without custom framing. Keep `RpcSerializationSessionFactory`'s session-isolation
policy; delete the marker-byte envelope. The ~30 historical serialization bug post-mortems in
`/src/Rpc/docs/` are the cost record of fighting this hand-rolled layer.

## D3. ⚠️ Delivery mode: right API, unwired implementation

**The decision.** `[RpcMethod(DeliveryMode = Reliable | Unreliable | ReliableOrdered)]` exists and is
used in sample interfaces; actual sends use one global `RpcTransportOptions.EnableReliableDelivery`
boolean for all traffic.

**Verdict.** The API is exactly what a game library needs and is a genuine differentiator — but the
framework never reads the attribute, so today it's decorative, and worse, it teaches users a contract
the runtime doesn't honor. Config knobs `MaxConcurrentRequests`, `MaxRetryAttempts`, `ReliableRetryCount`
share this defined-but-unenforced pattern.

**Fix:** resolve the attribute from the invokable's method metadata (cheap once D1 lands — the
invokable knows its method), map it to transport channels (LiteNetLib and Ruffles both support
per-send delivery classes), and default unattributed methods to ReliableOrdered. Audit every options
property: wire it or delete it. Dead configuration is worse than no configuration.

## D4. ❌ No reconnection; connection loss is terminal

`OutsideRpcClient.OnConnectionClosed` ends at `// TODO: Implement reconnection logic if needed`. For
a UDP game library, transient loss is the *normal case* — WiFi blips, NAT rebinding, server restarts.
Every consumer would have to build their own reconnect layer (the Shooter client's 4,285-line service
file is largely that layer, hand-built). **Fix:** reconnection with exponential backoff, session
resumption semantics (what happens to pending requests and observer registrations), and a documented
connection-state event model. The Shooter's scar tissue is the requirements document.

## D5. ⚠️ Actor semantics: reasonable scope cuts, two dangerous omissions, all undocumented

**Deliberately absent and rightly so** for a real-time zone server: persistence, reminders, streams,
transactions, cluster membership. Keep them out; document them as out of scope.

**Wrongly absent:**
- **Single-threaded turn-based execution** — requests dispatch concurrently onto the same grain
  instance with no gate. This silently discards the one Orleans property that most changes how you
  write code. Orleans developers *will* write unguarded mutable grain state and get heisenbugs.
  Fix: per-activation work-item queue (a lightweight `ActivationTaskScheduler` equivalent), with an
  opt-out attribute for genuinely reentrant/stateless grains.
- **Lifecycle + eviction** — `OnActivateAsync`/`OnDeactivateAsync` never fire and `RpcCatalog`
  activations are never collected (unbounded memory per unique grain id). Fix: invoke lifecycle
  hooks; add idle-based deactivation with configurable timeout.

**Positioning consequence:** with those two fixed, "Orleans-native RPC" is honest; without them, the
Orleans resemblance actively misleads. Either way, ship a "differences from Orleans" page as
first-class user documentation (a draft exists at `docs/Differences-from-Orleans.md` — promote and
maintain it).

## D6. ⚠️ Zone routing in the framework — right idea, layering violation in execution

Zone-aware multi-server connection management (`RpcConnectionManager`, `RpcClientMultiplexer`,
routing strategies) is a real differentiator; no competing library has it. But: the server's
handshake **reflectively probes for `Shooter.ActionServer.Simulation.IWorldSimulation`** to compute
its zone id, and `Shooter.*` conventions also appear in `OutsideRpcClient` and
`RpcGrainReferenceRuntime.Cast`. Sample-specific code inside the framework is a correctness smell and
an embarrassment risk for the upstream pitch.

**Fix:** an `IZoneProvider` (server) / routing-metadata contract (handshake) abstraction; the Shooter
implements it in app code. Also fix the multiplexer's sync-over-async
(`GetAwaiter().GetResult()` on the routing path — thread-pool starvation risk under load).

## D7. ⚠️ DI coexistence via keyed services — right goal, ordering-dependent execution

Registering RPC services keyed as `"rpc"` *and* unkeyed (where "RPC overwrites Orleans" depending on
registration order, per `docs/Differences-from-Orleans.md`) makes correct composition depend on call
order in `Program.cs` — the classic source of "works on my machine" DI bugs, acknowledged by the
fork's own `ORLEANS-COUPLING-FRAGILITY.md`.

**Fix:** RPC never registers unkeyed defaults when Orleans is present; unkeyed convenience
registrations happen only in an explicit `UseOrleansRpcStandalone()` mode. Provide
`IRpcClientFactory` / extension accessors so app code never resolves by magic string. Add a startup
diagnostic that detects ambiguous registrations and fails fast with a clear message.

## D8. ❌ Transport event loops: polling with `Task.Delay(15)`

The LiteNetLib transport polls `PollEvents()` on a `Task.Run` loop sleeping 15 ms between iterations —
injecting up to ~15 ms latency on every receive *in a library whose reason to exist is sub-10 ms
latency*. Combined with: `ToArray()` per send, fresh `byte[]` per receive, non-thread-safe peer
dictionaries mutated on the poll thread and read from senders, `async void` receive dispatch, and
server-side peer lookup by IP address only (clients behind one NAT collide).

**Fix:** dedicated receive thread with event-based triggering (LiteNetLib supports this natively);
pooled buffers (`ArrayPool`/`MemoryPool`) end to end; `ConcurrentDictionary` or single-writer
discipline for peer state; key peers by full endpoint (address+port) or connection id. This is
mechanical work with an outsized credibility payoff — it's the first place a game-networking
reviewer will look.

## D9. ⚠️ PSK security: sound crypto, unsound default

AES-256-GCM with HMAC challenge-response is a reasonable design, and the authorization filter layer
(`[Authorize]`/`[RequireRole]`) is the best-tested part of the codebase. But
`PskEncryptedTransport` treats any connection that doesn't open with a PSK `HELLO` as a
**pass-through connection and forwards its traffic unencrypted** — so encryption is opportunistic,
and a client (or attacker) bypasses it by skipping the handshake.

**Fix:** when PSK is configured, unauthenticated traffic is rejected, full stop; pass-through becomes
an explicit `AllowUnencrypted` opt-in for migration scenarios. Add server authentication to the
handshake. Do this before inviting security-minded reviewers via the upstream pitch.

## D10. ✅→⚠️ The fork-and-rename strategy itself

**At the time: the right call.** Granville RPC needs Orleans internals; `InternalsVisibleTo` is
compiled into signed upstream assemblies; therefore rebuild — and if you rebuild, renaming to
`Granville.Orleans.*` to avoid impersonating Microsoft packages was the ethical and legally prudent
choice. The naming scheme (`-granville-shim` suffix etc.) is well thought out.

**Now: actively look for the exit.** Three paths out, in order of preference:

1. **`[UnsafeAccessorType]` / `[UnsafeAccessor]` (.NET 8–10)** — the runtime now supports
   zero-overhead access to internal members, and (via `UnsafeAccessorType`, string-named types) to
   internal *types*, without IVT. If Granville RPC's internal surface (~10 types:
   `GrainReferenceShared`, `GrainReferenceActivator`, `MessageFactory`, `CodecProvider`,
   `SerializerSessionPool`, `IRuntimeClient`, …) can be reached this way against **stock
   `Microsoft.Orleans.*` packages**, the entire fork collapses into a normal NuGet package. Needs a
   ~2–3 day spike; note that D1 (generated invokables) *reduces* the internal surface first, so do
   the spike after D1. High payoff, moderate probability.
2. **Upstream extensibility SPI** — the pitch (see roadmap phase 5): make the enumerated surface a
   supported public extension point for alternate transports. Slow, uncertain, but the best outcome
   for everyone; UnsafeAccessor can be the bridge while waiting.
3. **Status quo fork** — viable but pay the tax forever (see D11).

## D11. ❌ The build/packaging machinery (as it stands)

The *source* delta is exemplary (~280 lines, documented, sidecar `AssemblyInfo.Granville.cs` files).
The *machinery* is not: ~66 scripts in `granville/scripts/` (20 of them `Fix-*.ps1` one-offs), ~40
more in `compatibility-tools/`, regex surgery on generated nuspecs, mutually-exclusive
`Directory.Build.targets` variants swapped by file-copy, a committed generator `.exe`, an isolated
`codegen-build/` sandbox, and stale sync docs (header says revision 81; actual is 203). Each piece
was a rational response to a real problem; the accumulation is unmaintainable and — importantly —
mostly *disposable* if D10's exit lands.

**Fix (independent of D10):** consolidate to ≤6 canonical scripts (build, pack, shim, clean, bump,
sync) with everything else moved to `historical/`; replace nuspec regex with MSBuild pack properties
where possible; build the generator from source in-pipeline instead of committing the `.exe`; make
the sample's package pins tolerant (`9.1.2.*`) so a fresh build satisfies them. **Don't gold-plate
this if the UnsafeAccessor exit looks likely** — spike D10 first, then decide how much machinery
deserves to survive.

## D12. ❌ Upstream sync as an event instead of a routine

No `upstream` git remote configured; last upstream merge base Feb 2025 (9.1.2); upstream now 10.2.1;
a stalled `granville-old-9.2.0-preview` branch; sync docs stale. For a project whose stated goal is
lockstep releases, syncing must be boring: a configured remote, a written per-release checklist, a
script that automates the mechanical parts, and a policy of tracking every stable release even when
nothing is published. The 9.1.2 → 10.2.x jump is the hard one (Orleans 10 changed serialization
internals — ArcBuffer, codec changes — squarely in RPC's coupling zone); after D1 reduces internal
coupling, subsequent bumps should be days, not weeks.

## D13. ⚠️ Sample strategy: one 21.6k-LOC flagship and nothing else

The Shooter was the right *experiment* — it forced zone handoff, observer callbacks, Orleans+RPC
coexistence, and UFX integration into reality. It is the wrong *only sample*: first contact with the
project is a distributed system that doesn't build from a clean clone (unbuilt local feed + exact
version pins), with critical open bugs and a 4,285-line client service. **Fix:** a `HelloRpc`
minimal pair (server + client, <300 LOC, builds against published or freshly-built packages, shows
reliable + unreliable calls and an observer callback) becomes the front-door sample; the Shooter is
repositioned as the advanced/stress demo. The Shooter's client service should be decomposed so the
reconnect/zone logic it hand-rolled migrates into the framework (D4/D6) and what remains is game code.

---

## Summary of wrong turns (the honest list)

1. Reimplementing dispatch instead of shipping Orleans' generated invokables over the wire (D1) —
   root cause of the fragility cluster: method IDs, hash fallback, reflection workarounds, custom framing.
2. Dropping the single-threaded activation guarantee silently (D5) — the most dangerous omission for
   the target audience.
3. No reconnection (D4) — pushed the hardest networking problem onto every consumer.
4. Polling transports with allocation-heavy paths (D8) — contradicts the project's stated purpose.
5. Sample logic hardcoded in the framework (D6) and defined-but-unwired APIs (D3) — prototype habits
   that survived into the public surface.
6. Letting build machinery and upstream drift accumulate unbounded (D11, D12).

None of these is architectural bedrock; all are replaceable without changing the project's shape.
The decisions that *are* bedrock — reuse Orleans serialization and codegen, coexist with Orleans in
one process, zone-based decentralized servers, swappable UDP transports, honest package naming —
survive scrutiny well.

*Derived from three structured code reviews (framework, sample, fork machinery) conducted 2026-07-08,
plus direct verification of the dispatch path (`RpcGrainReferenceRuntime.cs`, `RpcMessage.cs`,
`RpcConnection.cs`). The prioritized work plan lives in [/granville/ROADMAP.md](../ROADMAP.md).*
