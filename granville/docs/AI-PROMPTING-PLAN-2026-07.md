# AI Execution Plan — models, effort, prompts (July 2026)

How to execute [/granville/ROADMAP.md](../ROADMAP.md) using Claude Code sessions: which model runs
each work package, at what thinking effort, with a copy-pasteable prompt — plus a matching
validation prompt for a fresh session. Companion to
[CRITICAL-REVIEW-2026-07.md](CRITICAL-REVIEW-2026-07.md) (D# references).

For every work package fully expanded through two fix/re-validate rounds with pre-assigned report
paths, ready to copy/paste stage by stage, see [AI-PROMPTS-2026-07.md](AI-PROMPTS-2026-07.md).

## Operating model

**Model tiers** (assign by the *shape* of the work, not its size):
- **Fable 5 (high effort)** — novel design under subtle constraints: wire-protocol changes,
  concurrency semantics, security, research spikes. Anything where a wrong-but-plausible answer is
  expensive.
- **Opus 4.8** — strong generalist; its 1M-context option is the tool for work that must *hold a lot
  in view at once*: the upstream merge, the 4.3k-line client decomposition, sweeping many build
  scripts. Extended thinking on; fast mode for mechanical passes.
- **Sonnet 5** — well-specified implementation and refactoring where the critical review already
  states the target. Cheap enough to run liberally and to use as first-pass validator.

**Session rules** (bake into every run):
1. One work package per session; worktrees if running packages in parallel.
2. Architecture-shifting packages go through **OpenSpec** (`openspec/AGENTS.md`): proposal →
   your approval at the gate → implement → archive. Marked "OpenSpec: yes" below.
3. Implementer writes the tests for its own package (ROADMAP 1.7); validator runs and extends them.
4. **Validation is a fresh session** (clean context, no anchoring on the implementer's rationale),
   preferably a different model, given the commit range + spec and told to *break* it, not admire it.
5. Record actual effort next to the ROADMAP estimates when a package closes.

**Standard preamble** — paste at the top of every implementer prompt below:

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.
--

**Standard validation prompt template** — new session, after the implementer finishes:

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item(s) {D#} and the OpenSpec change
`openspec/changes/{id}/` (if present). Adversarially review commits (identify them
yourself via `git log --oneline` — they're the most recent commits on this branch
touching the relevant paths) against that spec. Your job is to find what's wrong, not to
summarize what's right: hunt for correctness bugs, race conditions, unwired options,
behavior the spec promises but the code doesn't deliver, and missing test coverage.
Build the solution, run the test suite under `test/Rpc/`, and write at least two new
tests that attempt to break the change. Report findings ranked by severity; do not fix
anything unless I ask.
--

## When the validator has findings — the fix loop

Validator reports are input, not verdicts: adversarial reviewers overreach by design, so expect a
mix of real bugs, spec disagreements, pre-existing issues, and false positives.

1. **Persist the report.** Save the validator's findings verbatim to
   `openspec/changes/<change-id>/reviews/validation-N.md` (or `granville/docs/reviews/<WP>-N.md`
   for non-OpenSpec packages). Sessions work from files, and the trail shows what each validator
   claimed vs what survived.
2. **Triage** (you, two minutes — or delegate as the fix session's first task): sort findings into
   fix / dispute / out-of-scope-or-pre-existing / defer.
3. **Fix session: fresh session at the original implementer's tier** (Fable 5 packages get Fable 5
   fixes; drop to Sonnet 5 only if triage shows purely mechanical survivors). Fresh, not resumed —
   the old session's rationale is exactly the anchoring the validator didn't have.
4. **Tiebreaker rule:** a disputed finding is real iff a failing test can demonstrate it. The fix
   session must either write that failing test (then fix it) or document why the finding is
   unreproducible (then reject it in the review file). No opinion-vs-opinion loops.
5. **Re-validate:** same validator tier, fresh session, scoped to the fix commits + the findings
   list — each item confirmed fixed / rejected-with-reason / deferred, plus a regression check.
6. **Two iterations max.** A third round means the spec is ambiguous — stop and resolve it with the
   human at the OpenSpec proposal level, then restart the loop.

**Fix-session prompt template:**

--
[standard preamble] Fix pass for {WP-id} ({change-id}). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (this package's entry and the fix loop),
the OpenSpec change `openspec/changes/{change-id}/`, and the validator report at
{review-file}. For each finding, in order of severity: independently verify it before
changing anything — the validator can be wrong; reproduce the failure (write the failing
test) or, if you cannot, mark it disputed in the review file with your reasoning and
move on. Fix confirmed findings with tests; leave out-of-scope findings untouched but
record them (new issue file or ROADMAP note). Update the review file with the
disposition of every finding: fixed / rejected (why) / deferred (where tracked). Then
prepend a `Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short SHAs
of the commits you just made) to the top of the review file, so the next stage can find
them without being told.
--

**Re-validation prompt template:**

--
Fresh review, {validator model}. Read {review-file} (now annotated with dispositions)
and the fix commits (identify them yourself via `git log --oneline` — look for a `Fix
commits: <first>..<last>` note the fix session should have prepended to the top of
{review-file}; if missing, they're the most recent commits since the prior review). For
each original finding, verify the claimed disposition: fixed items have a test and the
test fails on the pre-fix commit; rejected items' reasoning holds; deferred items are
actually tracked. Then check the fixes themselves for regressions. Report anything that
doesn't hold up; if all dispositions verify, say so plainly.
--

---

## Phase 1 — Core correctness

### WP-A · 1.1 Generated invokables over the wire — **Fable 5, high** · OpenSpec: yes
Recommended first. Everything else in Phase 1 gets easier after it.

**Prompt:**
--
[standard preamble] Implement ROADMAP item 1.1 / critical-review D1+D2: replace
Granville RPC's ordinal method-ID dispatch with Orleans' generated invokables serialized
over the wire. Start with an OpenSpec change proposal (`change-id:
replace-method-dispatch-with-invokables`) covering: new `RpcRequest` payload (serialized
`IInvokable`, drop `MethodId`/`ReturnTypeName`/custom `0xFF` framing), server-side
`SetTarget`+`Invoke()` dispatch replacing `MethodInfo.Invoke`
(`src/Rpc/Orleans.Rpc.Server/RpcConnection.cs`), deletion of
`GetMethodId`/`GetMethodArguments` and the reflection workaround
(`src/Rpc/Orleans.Rpc.Client/Runtime/RpcGrainReferenceRuntime.cs`), retention of
session-isolation policy from `RpcSerializationSessionFactory`, and an
interface-manifest hash exchanged at handshake that fails loudly on contract mismatch.
Wait for my approval at the gate, then implement. Tests must cover: dispatch correctness
incl. overloads, contract-mismatch rejection, and a regression test proving an
interface-method insertion no longer misroutes calls. Verify end-to-end with the test
suite in `test/Rpc/`.
--

**Validate:** Opus 4.8 (extended thinking), template above with D1+D2. Ask it specifically to try
overloaded methods, generic-argument methods, and a client/server built from *different* versions of
a contract assembly.

### WP-B · 1.2 Wire `[RpcMethod(DeliveryMode)]` — **Sonnet 5, high thinking** · after WP-A
**Prompt:**
--
[standard preamble] Implement ROADMAP 1.2 / D3: make `[RpcMethod(DeliveryMode=...)]`
real. Resolve the attribute from the invokable's method metadata (post-WP-A this is
available at send time), map to per-send delivery classes in both transports
(`src/Rpc/Orleans.Rpc.Transport.LiteNetLib/`, `.../Orleans.Rpc.Transport.Ruffles/`);
default unattributed methods to ReliableOrdered. Then audit every property on
`RpcTransportOptions` and related options classes: wire it or delete it — no
defined-but-unenforced settings may remain (D3 lists suspects: `MaxConcurrentRequests`,
`MaxRetryAttempts`, `RetryDelayMs`, `ReliableRetryCount`). Tests: a reliable-attributed
and unreliable-attributed method on one interface observably use different transport
channels (assert via transport-layer test hooks).
--

**Validate:** Sonnet 5, template with D3; grep-gate that no options property lacks a reader.

### WP-C · 1.4 Transport hardening — **Sonnet 5, high thinking** · independent
**Prompt:**
--
[standard preamble] Implement ROADMAP 1.4 / D8 in
`src/Rpc/Orleans.Rpc.Transport.LiteNetLib/` and `.../Ruffles/`: (1) replace the
`Task.Run` + `Task.Delay(15)` poll loop with event-driven receive (LiteNetLib supports
this natively; match the pattern in Ruffles as closely as its API allows); (2) eliminate
hot-path allocations — no `ToArray()` per send, no `new byte[]` per receive; use
`ArrayPool`/pooled writers end-to-end; (3) make peer state thread-safe (today plain
Dictionaries are mutated on the poll thread and read from senders); (4) key server-side
peers by full endpoint or connection id, never IP alone (NAT collision bug, D8); (5)
remove per-call LogDebug/LogTrace from send/receive paths (keep them behind IsEnabled
guards only where diagnostic value is high); (6) replace `async void` receive dispatch
with a bounded dispatch path. Add a stress test: N concurrent clients exchanging
messages while connections churn, run under the existing test tree.
--

**Validate:** Opus 4.8 (extended thinking) — concurrency review of the diff, then run the stress
test repeatedly; ask it to reason about every field accessed from more than one thread.

### WP-D · 1.3 Reconnection — **Fable 5, high** · OpenSpec: yes · after WP-C
**Prompt:**
--
[standard preamble] Implement ROADMAP 1.3 / D4: connection resilience for Granville RPC
clients. OpenSpec proposal first (`change-id: add-client-reconnection`) defining
semantics precisely: reconnect with exponential backoff + jitter; fate of in-flight
requests (fail-fast vs retry — pick fail-fast with a clear exception type, document
why); observer/async-enumerable re-registration; connection-state event model
(`Connecting/Connected/Reconnecting/Failed`) exposed to consumers; interaction with
zone-aware multi-connection management in `RpcConnectionManager`. Requirements source:
the hand-rolled logic in
`granville/samples/Rpc/Shooter.Client.Common/GranvilleRpcGameClientService.cs`
(watchdogs, health monitoring, pre-established connections) — extract what it *needed*,
implement it properly in the framework, and note in the proposal which parts of that
file become deletable. Gate, implement, test: kill/restart a test server mid-traffic and
assert recovery; drop UDP traffic and assert state transitions.
--

**Validate:** Opus 4.8, template with D4; ask it to script chaos scenarios (server restart, port
change, half-open connections) beyond the shipped tests.

### WP-E · 1.5 Turn-based execution + lifecycle + eviction — **Fable 5, high** · OpenSpec: yes
**Prompt:**
--
[standard preamble] Implement ROADMAP 1.5 / D5. OpenSpec proposal (`change-id:
add-activation-semantics`) covering: (1) per-activation serial execution — requests to
one grain activation execute one turn at a time (lightweight work-queue per activation
in `RpcCatalog`/`SimpleRpcGrainContext`, `src/Rpc/Orleans.Rpc.Server/`), with
`[Reentrant]` (or an RPC-specific attribute) opting out; (2) grain lifecycle —
`OnActivateAsync`/`OnDeactivateAsync` actually invoked (today
`SimpleRpcGrainContext.Activate/Deactivate` are no-ops); (3) idle activation eviction
with configurable timeout (today `RpcCatalog._activations` grows forever). Follow
Orleans' semantics as the reference (per CLAUDE.md: follow Orleans' pattern unless
there's a good reason not to) but keep the implementation minimal — no full scheduler
port. Tests: interleaving test proving serial turns (two slow calls to one activation
never overlap), lifecycle hook invocation, eviction under idle + non-eviction under
load.
--

**Validate:** Opus 4.8 (extended thinking): race-hunt the queue implementation; verify an awaited
`Task.Delay` inside a grain method doesn't deadlock the activation queue; check eviction vs
in-flight-request races.

### WP-F · 1.6 De-Shooter the framework — **Sonnet 5, medium** · independent, do early
**Prompt:**
--
[standard preamble] Implement ROADMAP 1.6 / D6: remove all `Shooter.*` knowledge from
`/src/Rpc/`. Known sites: `RpcServer.HandleHandshake` reflectively probing
`Shooter.ActionServer.Simulation.IWorldSimulation` for zone id; convention fallbacks in
`OutsideRpcClient` (~line 888) and `RpcGrainReferenceRuntime.Cast` (~line 199) — grep
for more. Replace zone detection with an `IZoneProvider` abstraction the host registers
(server advertises zone metadata in the handshake ack); implement it in
`Shooter.ActionServer` app code. Also fix `RpcClientMultiplexer` sync-over-async
(`GetAwaiter().GetResult()` on routing paths) with proper async flow. Gate: `grep -ri
shooter src/Rpc/` returns nothing; Shooter sample still builds and zone routing still
works.
--

**Validate:** Sonnet 5, template with D6, plus run the Shooter AppHost briefly (`sh:start` skill /
`rl.sh`) to confirm zone assignment still functions.

## Phase 2 — Orleans 10.2.x + fork exit

### WP-G · 2.1 UnsafeAccessor fork-exit spike — **Fable 5, high (max available)** · research
**Prompt:**
--
[standard preamble] Research spike, ROADMAP 2.1 / D10 — no production code. Question:
can Granville RPC's remaining Orleans-internal access (post-WP-A surface; enumerate it
first by grepping `src/Rpc/` for the types listed in D10/the fork-machinery analysis:
`GrainReferenceShared`, `GrainReferenceActivator`, `GrainReferenceRuntime`,
`MessageFactory`, `CodecProvider`, `SerializerSessionPool`, `IRuntimeClient`,
`GrainInterfaceTypeToGrainTypeResolver`, `Orleans.*.Internal` namespaces) be satisfied
with `[UnsafeAccessor]` / `[UnsafeAccessorType]` against **stock `Microsoft.Orleans.*`
NuGet packages**, eliminating the fork? Build a minimal prototype project that
references official Orleans packages and exercises each required member through
accessors; check TFM constraints (`UnsafeAccessorType` availability — likely net10.0)
against our target frameworks. Deliverable: `granville/docs/FORK-EXIT-SPIKE.md` with a
table (API → reachable? → mechanism → caveats), the prototype under `granville/test/`,
and a go/no-go recommendation with migration outline and effort estimate. Web research
is allowed and encouraged for runtime feature status.
--

**Validate:** none needed beyond the prototype compiling and running; have **Opus 4.8** sanity-read
the conclusions doc for overclaims.

### WP-H · 2.2–2.3 Orleans 10.2.x bump — **Opus 4.8, 1M context, extended thinking** · OpenSpec: exists
**Prompt:**
--
[standard preamble] Execute the Orleans 10 upgrade. An OpenSpec change
`upgrade-orleans-10` already exists under `openspec/changes/` — read it first and
reconcile it with current reality (it may predate the July 2026 assessment; update its
tasks rather than starting a parallel plan). Steps: add the `upstream` remote
(`https://github.com/dotnet/orleans.git`), fetch, and merge the v10.2.x tag onto a
branch (`orleans-10-upgrade`); resolve conflicts favoring upstream for untouched files
and preserving our documented modifications
(`granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md` — update it as you go); fix
Granville RPC against Orleans 10's serialization changes (ArcBuffer, codec changes —
this is the expected break zone; if a serialization issue resists two solid attempts,
stop and write up the failure precisely instead of hacking around it, and flag it for
escalation to a Fable 5 session); update `VersionPrefix` to 10.2.x and reset
`GranvilleRevision`; get `Orleans.sln` building and upstream BVT tests passing, then
`test/Rpc/` passing, then the shim generation working. Finally write
`granville/scripts/sync-upstream.ps1` + a checklist doc capturing the routine (ROADMAP
2.3). Do NOT merge to main — leave the branch for review.
--

**Validate:** Sonnet 5 (fast triage): build both solutions, run test suites, diff the shim package
contents old-vs-new, and confirm MODIFICATIONS-TO-UPSTREAM.md matches `git diff` reality against
the new merge base.

### WP-I · 2.4 DI coexistence cleanup — **Opus 4.8, extended thinking** · after WP-A
**Prompt:**
--
[standard preamble] Implement ROADMAP 2.4 / D7. Today RPC registers services both keyed
("rpc") and unkeyed, and correctness depends on registration order relative to Orleans
(`src/Rpc/docs/Differences-from-Orleans.md` documents the overwrite behavior;
`src/Rpc/docs/reference/ORLEANS-COUPLING-FRAGILITY.md` documents the fragility). Change
to: keyed-only registrations when Orleans is detected in the container; unkeyed
convenience registrations only via an explicit standalone mode
(`UseOrleansRpcStandalone()` or equivalent); typed accessors (`IRpcClientFactory` or
extension methods) so consumers never resolve by magic string; a startup diagnostic that
fails fast with a clear message when ambiguous registrations are detected. Mind
constructor-injection vs post-construction `ConsumeServices()` patterns (CLAUDE.md note
on circular dependencies). Update the Shooter sample and `Differences-from-Orleans.md`.
Tests: Orleans-then-RPC, RPC-then-Orleans, and standalone registration orders all
resolve the correct services.
--

**Validate:** Sonnet 5, template with D7; add a test the implementer didn't write.

## Phase 3 — First contact & packaging

### WP-J · 3.1–3.2 HelloRpc + one-command bootstrap — **Sonnet 5, medium**
**Prompt:**
--
[standard preamble] Implement ROADMAP 3.1–3.2. (1) Create `granville/samples/HelloRpc/`
— server + client console apps, under 300 LOC total, demonstrating: a reliable RPC call,
an unreliable-attributed method, an observer callback, and clean shutdown; heavily
commented as the project's front-door sample; wire it into the samples solution. (2)
Create `granville/scripts/bootstrap.ps1`: from a clean clone, build Granville packages,
set up the local feed, build and run HelloRpc — one command, no prior knowledge. (3)
Change sample package pins from exact revisions (e.g. `9.1.2.203`) to tolerant ranges
(`9.1.2.*`) so a fresh local build satisfies them. Acceptance test: simulate a stranger
— in a pristine `git worktree`, run only `bootstrap.ps1` and confirm HelloRpc runs; fix
everything that gets in the way; document any genuinely unavoidable prerequisite (e.g.
Aspire workload) in the README it prints.
--

**Validate:** Sonnet 5, fresh session, one instruction: "Clean worktree of this repo. Follow
`granville/README.md` quick start as a newcomer would. Report every point of friction." 

### WP-K · 3.3 Build machinery consolidation — **Opus 4.8, 1M context** · after WP-G decision
**Prompt:**
--
[standard preamble] Implement ROADMAP 3.3 / D11 — scope first: read
`granville/docs/FORK-EXIT-SPIKE.md`; if the fork exit is a go, consolidate only what
survives. Reduce `granville/scripts/` (~66 scripts) + `granville/compatibility-tools/`
(~40) to ≤6 canonical entry points (build, pack, shims-if-still-needed, clean,
bump-version, sync-upstream), moving the rest to `historical/`; replace regex-on-nuspec
post-processing with MSBuild pack properties where feasible; build the type-forwarding
generator from source in the pipeline (delete the committed `.exe`); reconcile the
`Directory.Build.targets` variants story (`.original`/`.compatibility`/ `.pack`) into
documented, selectable configurations rather than file-swapping. Prove the consolidated
pipeline by producing packages and running WP-J's bootstrap from clean.
--

**Validate:** Sonnet 5: run every canonical script from a clean worktree; diff produced package
contents against pre-consolidation output.

### WP-L · 3.4–3.5 Publish + docs curation — **Sonnet 5, medium** (human-in-loop for nuget.org)
**Prompt:**
--
[standard preamble] Implement ROADMAP 3.4–3.5. (1) Prepare nuget.org publication of
`Granville.Rpc.*`: package metadata (description, tags, repo URL, license, README
embedding), a `publish.ps1` that pushes with an API key I will supply — stop before
actually pushing. (2) Docs curation: promote `src/Rpc/docs/Differences-from-Orleans.md`
to a first-class, current, user-facing document (verify each claim against the
post-Phase-1 code); move bug-diary/historical docs under `historical/`; refresh
`src/Rpc/README.md` (stale July-2025 benchmark framing, Quick Start code accuracy) and
sample READMEs; ensure `granville/README.md` status section reflects Phase 1–2 outcomes.
Alpha honesty: every user-facing doc states what is and isn't Orleans semantics and
current limitations.
--

**Validate:** Opus 4.8 (fast mode): fact-check pass — every capability claim in user-facing docs
must be traceable to code or a test; list unverifiable claims.

## Phases 4–5 — Shooter, security, pitch

### WP-M · Shooter stabilization — **Opus 4.8, 1M context**; zone bugs may use the existing `shooter-zone-debugger` agent
**Prompt:**
--
[standard preamble] ROADMAP Phase 4. Framework Phase 1 has landed; now stabilize the
Shooter. (1) Re-test each issue in `granville/samples/Rpc/issues/` and `KNOWN-ISSUES.md`
against current bits — close what WP-C/WP-D fixed, with evidence. (2) Decompose
`Shooter.Client.Common/GranvilleRpcGameClientService.cs` (4,285 LOC): delete hand-rolled
reconnect/health logic superseded by the framework (see the WP-D proposal's deletability
notes), extract zone-transition UX logic into focused classes, remove `[CHAT_DEBUG]`-era
logging and reflection probes. (3) Chase remaining criticals (client hang 42–45s,
zone-transition deadlock) using `granville/samples/Rpc/docs/` debugging guides; use the
`sh:*` skills to run and analyze. Goal: `run-tests.sh --simple` green + a 15-minute
3-bot soak with zero deadlocks/hangs in logs.
--

**Validate:** run the soak again in a fresh session (Sonnet 5) and grep logs for the failure
signatures listed in the issues; confirm issue files were updated honestly.

### WP-N · PSK security fix — **Fable 5, high** · OpenSpec: yes (security pattern change)
**Prompt:**
--
[standard preamble] Implement ROADMAP Phase 5 security item / D9. In
`src/Rpc/Orleans.Rpc.Security/` (`PskEncryptedTransport`): when PSK is configured,
reject unauthenticated/non-handshake traffic outright — the current
pass-through-unencrypted fallback is a downgrade vulnerability; pass-through becomes an
explicit `AllowUnencrypted` opt-in flagged as insecure in docs. Add server
authentication to the handshake (mutual proof, not just client-proves-to-server); review
the single `_clientHandshakeCompletion` field for multi-connection correctness; check
nonce/replay handling in the AES-GCM usage. OpenSpec proposal first (`change-id:
enforce-psk-encryption`) since this changes security behavior. Tests: unauthenticated
client is rejected; downgrade attempt fails; wrong-PSK fails cleanly; replayed handshake
fails.
--

**Validate:** fresh **Fable 5, high** session: "Adversarially attack the PSK transport in
`src/Rpc/Orleans.Rpc.Security/` at commits (identify them yourself via `git log --oneline` — they're the most recent commits on this branch touching the relevant paths): attempt downgrade, replay, reflection,
wrong-key, and connection-confusion attacks in test form. Also run the repo's `/security-review`
skill over the diff." 

### WP-O · Upstream pitch — **Fable 5, high**; you co-edit before posting
**Prompt:**
--
[standard preamble] Draft the dotnet/orleans pitch (ROADMAP Phase 5, critical-review D10
path 2). Read `granville/docs/FORK-EXIT-SPIKE.md` and the fork-machinery internal-API
inventory (assessment §3 / critical review D10). Produce
`granville/docs/upstream-pitch/DRAFT-ISSUE.md`: a GitHub discussion/issue proposing a
supported extensibility surface for alternate transports/dispatchers — transport-neutral
framing, concrete API list with per-API justification, published Granville.Rpc as the
motivating case, offer to contribute and maintain. Tone: humble, concrete, zero
entitlement; acknowledge maintainer support-cost concerns and propose the smallest
viable surface (if the UnsafeAccessor spike succeeded, frame as "bless/stabilize this
surface"). Include a short appendix mapping each requested API to what breaks without
it. I will edit before posting — do not post anything.
--

**Validate:** you, plus optionally an Opus 4.8 red-team read: "You are a skeptical dotnet/orleans
maintainer. What's your first objection to this proposal, and what in the draft fails to
preempt it?"

---

## Suggested calendar

| Order | Packages | Notes |
|---|---|---|
| 1 | WP-F, WP-C | independent, start immediately (parallel worktrees OK) |
| 2 | WP-A | the keystone; approve its OpenSpec proposal carefully |
| 3 | WP-B, WP-D, WP-E, WP-I | after WP-A (WP-D also after WP-C) |
| 4 | WP-G | spike; its outcome scopes WP-K and reshapes WP-H |
| 5 | WP-H | the big merge; branch, don't rush the review |
| 6 | WP-J, WP-K, WP-L | packaging wave |
| 7 | WP-M, WP-N | stabilization + security |
| 8 | WP-O | last, backed by everything above |

*Written 2026-07-08. Adjust model assignments freely as pricing/availability changes; the invariant
is the shape-of-work → tier mapping and the fresh-session adversarial validation loop.*
