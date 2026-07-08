# Granville RPC — Project Assessment (July 2026)

An honest, evidence-based assessment of the Granville Orleans fork: the viability of its premise, its
likely reception by the Orleans and game-development communities, and its fitness for the originating
use case (a C# team action/strategy game). Based on a structured review of the RPC framework
(`/src/Rpc/`, ~14.5k LOC), the Shooter sample (~21.6k LOC), the fork-maintenance machinery, and the
2026 competitive landscape.

---

## 1. Verdict in one paragraph

The premise is sound and the niche is real: no mainstream pure-.NET library offers an Orleans-style
typed actor/RPC programming model over game-grade UDP. The experiment succeeded — the Shooter demo
genuinely runs 30 Hz gameplay over UDP RPC across multiple zone servers with live handoff, reusing
Orleans' serializer and generated proxies. But the current implementation is **early alpha**: the
developer-facing surface (interfaces, attributes, hosting) is genuinely attractive, while the core has
correctness and performance liabilities that must be fixed before anyone should build a real game on
it. The fork-maintenance strategy is the project's biggest tax and its most fixable one: the true
source delta against upstream Orleans is ~280 lines, but the rename/shim scaffolding around it is
~120 scripts of fragile machinery — nearly all of which would evaporate if upstream granted an
extensibility path. **Recommended posture: continue, but reframe from "experiment" to "focused
alpha with a public roadmap," fix the top five core issues before publishing, and pitch upstream for
an extensibility SPI rather than InternalsVisibleTo.**

---

## 2. Viability of the premise

### The gap is real

Surveying the 2026 C# multiplayer landscape:

| Option | What it gives you | What it doesn't |
|---|---|---|
| LiteNetLib, Ruffles, ENet-CSharp | Battle-tested reliable-UDP transport | No programming model: hand-rolled packets, manual serialization, no typed contracts |
| Riptide | Lightweight connection + message API | Same: `message.AddFloat(...)`, no code generation, no DI/hosting integration |
| FishNet, Mirror, Netcode for GameObjects | Full high-level netcode | Unity-locked; useless for a plain .NET server or non-Unity client |
| Orleans | Virtual actors, typed interfaces, codegen serialization, persistence, clustering | TCP, cluster-internal; not designed for thousands of 30–60 Hz unreliable client updates |

An Orleans developer building a real-time game today writes *two* systems: Orleans for the meta layer
and a hand-rolled LiteNetLib protocol for the action layer, with nothing shared between them — not the
serializer, not the interfaces, not the DI container. Granville RPC's bet is that these can be one
mental model. That bet is **validated in principle** by the working Shooter demo and by benchmark
results (~1 ms RPC overhead over raw transport).

### The honest caveat: it's an RPC dispatcher wearing grain clothing

The implementation review found that the Orleans resemblance is currently skin-deep. What carries over:
grain interfaces, `GetGrain<T>(key)`, generated serialization, DI hosting. What does **not** carry
over: single-threaded turn-based execution per grain (requests dispatch concurrently with no
concurrency gate), grain lifecycle (`OnActivateAsync` is never called), activation eviction (grains
live forever once created), timers, reminders, streams, persistence, call filters, request context.

This is not fatal — for the action layer of a game, most of those omissions are *defensible design
choices* (you don't want persistence or reminders in a 60 Hz zone server). But two of them are
genuine correctness hazards (concurrency and lifecycle), and none of them are currently *documented as
choices*. The premise survives if the project is repositioned honestly: **"Orleans-native RPC for
real-time workloads — same contracts, same serializer, same host, deliberately not the same actor
semantics."** Claiming to be "Orleans over UDP" without that caveat would burn trust with exactly the
audience most likely to adopt it.

### Core technical debt that gates the premise

Five findings from the implementation review are serious enough to gate any public positioning
(details in section 6):

1. **Method dispatch by alphabetical ordinal** — client and server independently sort interface
   methods by name and match by index; any interface change silently misroutes calls. There is a
   hash-based fallback that can collide. This bypasses Orleans' generated invokers, which exist and
   solve exactly this problem.
2. **No reconnection logic** — a dropped UDP connection is terminal (`// TODO: Implement reconnection
   logic if needed`). Disqualifying for a game library.
3. **Per-method delivery mode is unwired** — `[RpcMethod(DeliveryMode = Unreliable)]` exists in the
   API and in sample code but the framework never reads it; delivery is a single global boolean.
   The headline game-networking feature is currently decorative.
4. **Allocation- and reflection-heavy hot path** — `ToArray()` per send, fresh buffers per receive,
   assembly-scanning + `MethodInfo.Invoke` dispatch, per-call debug logging of every argument field.
5. **Transport-level races and identity bugs** — non-thread-safe peer dictionaries; server-side peers
   matched by IP address only (multiple clients behind one NAT collide); a ~15 ms polling delay
   injected into every receive.

All five are fixable with known techniques (use the generated invokers; wire delivery mode through to
LiteNetLib channels; pool buffers; use the transport's event loop properly). None invalidates the
architecture. But **the premise is only viable if these are fixed** — they are the difference between
"interesting experiment" and "library people can trust."

**Premise verdict: viable and differentiated. The niche exists, nobody credible occupies it, and the
hard integration problems (serializer reuse, proxy interception, Orleans/RPC DI coexistence) are
already solved. The remaining work is hardening, not invention.**

---

## 3. Will Orleans people find this interesting?

**Moderately — with the right pitch, and with realistic expectations.**

Points in favor:

- **Orleans has gaming DNA.** It was built for Halo's services; game-backend articles remain a staple
  of Orleans advocacy. "What about the real-time layer?" is a recurring community question with no
  good answer today.
- **The fork discipline is genuinely respectable.** ~15 modified upstream files, ~280 lines, mostly
  `InternalsVisibleTo` and codegen plumbing, all documented; `Orleans.sln` still builds; upstream
  tests still run. This is the profile of a friendly fork, and maintainers notice that.
- **The internal-API inventory is valuable in itself.** The fork's existence documents precisely which
  internal surfaces an alternate-transport implementation needs: `GrainReferenceShared`,
  `GrainReferenceActivator`, `GrainReferenceRuntime`, `MessageFactory`, `CodecProvider`,
  `SerializerSessionPool`, `IRuntimeClient`, `GrainInterfaceTypeToGrainTypeResolver`, plus the
  `Orleans.Serialization.Internal` / `Orleans.Configuration.Internal` / `Orleans.Timers.Internal`
  namespaces. That is a concrete, reviewable extensibility proposal — far stronger than a vague
  "please make things public."

Points against:

- **Upstream adoption of `/src/Rpc/` is unrealistic** in any near term. Orleans maintainers are
  focused on reliability, durability (Durable Jobs/journaling in 10.x), and observability. A UDP RPC
  subsystem with game-specific semantics is outside their support envelope.
- **A raw InternalsVisibleTo grant to a third-party assembly is a hard sell** — it binds them to a
  specific external project and implicitly blesses it. The winnable version of the ask is a
  **supported extensibility SPI** (or selective `public`-ification of the surfaces above), framed as
  "enable alternate transports/dispatchers generally," with Granville as the motivating example. The
  precedent is good: Orleans 3.0 deliberately rebuilt networking on pluggable Bedrock abstractions.
- **Scrutiny cuts both ways.** If maintainers read the current core (ordinal method IDs, reflection
  dispatch), it undercuts credibility. The pitch should come *after* the hardening pass, not before.

**Expected reception: genuine interest from game-adjacent Orleans community members; polite interest
from maintainers; a real (not guaranteed) shot at an extensibility-SPI discussion if the ask is
framed as transport-neutral and arrives with a hardened, published library behind it.**

---

## 4. Will game developers find this interesting?

**A niche will — and it's a real niche, but be clear-eyed about its size.**

The addressable audience is **.NET-first developers building server-authoritative multiplayer with
dedicated servers** — Godot C#, MonoGame, Stride, custom engines, and Unity teams willing to run a
plain-.NET server with a thin client library. It specifically excludes the majority of C# game
developers, who live inside Unity's ecosystem and will pick FishNet/NGO because their tutorials,
transports, and object-sync models are Unity-native.

For that niche, the value proposition is strong and easy to state: *typed contracts and generated
serialization instead of hand-rolled packets; DI/hosting/Aspire-native servers; zone-based routing
built in; and if you use Orleans for your meta layer, one programming model end to end.* The
`IGameGranule` interface in the Shooter sample — `[RpcMethod(DeliveryMode=...)]`, `[ServerOnly]`,
`[OneWay]`, observer callbacks, `IAsyncEnumerable` streaming — is the single best advertisement the
project has. It looks like what game developers wish their protocol layer looked like.

What currently blocks any adoption, independent of code quality:

1. **A clean clone cannot build the sample** — it pins exact local-feed versions (`9.1.2.203`) that
   don't exist until undocumented root build scripts are run. First-contact failure at `dotnet restore`.
2. **Nothing is on nuget.org.**
3. **The fork tracks Orleans 9.1.2 (Feb 2025); upstream is at 10.2.1** — a full major version behind,
   which reads as "unmaintained" to an evaluator regardless of the truth.
4. **The showcase reads as a debugging battleground**: 6–7 active issues (several critical — client
   hangs, zone-transition deadlocks), a 4,285-line client service file, stale docs that misdescribe
   the architecture.

Game developers evaluate networking libraries pessimistically — they've all been burned. The current
repo would confirm their fears within ten minutes. The same repo, after a hardening-and-packaging
pass, would read as a credible early-stage library.

---

## 5. For your team action/strategy game specifically

**Yes — this is the strongest of the four questions, and it's the reason to keep going.**

The Shooter's architecture — Orleans silo for world coordination, identity, and persistence; RPC zone
servers for simulation; typed contracts shared across both — *is* the architecture of a team
action/strategy game. You have already paid the two costs that keep other developers out: learning
Orleans deeply, and building the UDP bridge. The programming-model payoff you hypothesized is real and
demonstrated: same interface style, same serializer, same host builder, from persistent player state
down to 30 Hz input.

Three sober qualifications:

- **Don't build gameplay on the current core.** The five gating issues (section 2) will surface as
  impossible-to-debug gameplay bugs — misrouted calls after an interface edit, players frozen after a
  packet-loss spike, GC hitches at tick rate. Fix the core first; it's weeks, not months (see roadmap).
- **The missing actor semantics matter more for strategy than for a shooter.** A team strategy game
  has more shared mutable state (economy, team objectives) where Orleans' single-threaded turn
  guarantee is what prevents heisenbugs. Either add an opt-in per-grain concurrency gate to RPC grains,
  or keep genuinely-shared state in the silo and treat RPC grains as stateless-ish zone facades.
- **Interface versioning discipline** will be mandatory once you have long-lived clients — the current
  dispatch makes any interface change a silent wire break. Generated invokers + a manifest version
  check solve this.

---

## 6. State of the project — scorecard

| Area | Grade | Summary |
|---|---|---|
| Premise / market gap | **A−** | Real, unoccupied niche; validated end-to-end; needs honest scoping of "Orleans model" claims |
| Developer-facing API design | **B+** | Interfaces, attributes, hosting story are attractive; several options/attributes are defined but unwired |
| Core implementation | **C−** | Working but early-alpha: ordinal method dispatch, no reconnect, unwired delivery modes, hot-path allocations, transport races |
| Orleans-model fidelity | **C** | Request/response + observers + IAsyncEnumerable work; no turn-based concurrency, lifecycle, timers, streams, persistence — mostly undocumented gaps |
| Security (PSK layer) | **C** | AES-256-GCM + HMAC handshake exists, but unencrypted pass-through fallback = downgrade vulnerability; authorization filters are the solid part |
| Test coverage | **D** | ~17 automated facts, happy-path only; no tests for dispatch stability, reconnect, loss, concurrency |
| Shooter sample as proof | **B** | Genuinely distributed, real UDP, zone handoff works — the experiment succeeded |
| Shooter sample as showcase | **D+** | Can't build from clean clone; critical open bugs; RPC story buried in 21.6k LOC of scar tissue |
| Fork hygiene (source delta) | **A−** | ~280 lines, documented, isolated; one stray debug edit in `GrainReference.cs` to revert |
| Fork machinery (build/shims) | **D** | ~120 scripts, regex nuspec surgery, committed .exe, stale sync docs, no upstream remote |
| Currency with upstream | **D** | Base is 9.1.2 (Feb 2025); upstream at 10.2.1 (Jun 2026); no routine sync process |
| Documentation volume | **B** | Extensive — but a large fraction is bug-diary/historical; needs curation into user-facing docs |

---

## 7. Recommended path (preview)

Ordered by leverage; detailed planning belongs to the next phase:

1. **Harden the core (gating).** Replace ordinal dispatch with Orleans' generated invokers + version
   check; implement reconnection; wire `DeliveryMode` through to transport channels; pool buffers and
   strip per-call debug logging; fix transport thread-safety and peer identity; remove `Shooter.*`
   references from framework code; decide and document the concurrency model. Add tests for each.
2. **Bump to Orleans 10.2.x** — do it *after* (or together with) core hardening, since moving to
   generated invokers reduces coupling to internals and makes the bump easier. Re-establish an
   `upstream` remote and a written, scripted sync routine.
3. **Make first contact survivable.** One-command bootstrap (`build + feed + sample run`), a minimal
   hello-RPC sample (hundreds of lines, not 21k), fix doc drift, triage the Shooter's critical bugs.
4. **Publish an honest alpha to nuget.org** (`Granville.Rpc.*` only; shims stay local/optional),
   with a README that states exactly what is and isn't Orleans semantics.
5. **Then pitch upstream** — an extensibility-SPI proposal with the concrete internal-API inventory,
   a working published library as the motivating case, and the offer to maintain the RPC layer as a
   community package. Fix the PSK pass-through before inviting security-minded eyes.

The InternalsVisibleTo/SPI outcome is the big prize: it would collapse the assembly renaming, the
~13 shim packages, and most of the 120-script build apparatus, shrinking this project from "a fork of
Orleans" to "a package that depends on Orleans" — which is what it wants to be.

---

*Assessment produced 2026-07-08 from three structured code reviews (RPC framework, Shooter sample,
fork machinery) plus landscape research. Companion detail lives in the review notes under
`granville/docs/` and the issue trackers under `granville/samples/Rpc/issues/`.*
