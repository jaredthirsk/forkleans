# AI Prompts — copy/paste pack (July 2026)

Every prompt needed to execute [ROADMAP.md](../ROADMAP.md) via
[AI-PROMPTING-PLAN-2026-07.md](AI-PROMPTING-PLAN-2026-07.md), fully expanded through two fix
passes with fresh validation after each pass. Each stage is self-contained and ready to paste into
a **new session** — file paths
for validation reports are pre-assigned so nothing needs to be improvised mid-run.

**How to use this file:**
- Work top to bottom within a work package. Package HTML metadata is authoritative for priority,
  dependencies, and closure; `next-prompt.ps1` refuses to cross an unsatisfied closure gate.
- Every stage names its model + effort. Start a fresh session, paste the prompt, run it to
  completion.
- If a validation stage comes back clean (no findings, or only trivial/disputed-and-rejected ones),
  skip the rest of that package's stages and move to the next package.
- If round 2 validation has real findings, run Stage 5 once and then its fresh final-verification
  stage. If that verification rejects any disposition, stop for a human spec conversation; there
  is no third fix pass.
- Each stage prompt ends by telling the session to mark itself done in this file (a
  `**Status: done.** ...` line under its stage) — `granville/scripts/next-prompt.ps1` relies on
  those markers to find the next pending stage. If a session forgets, add the line by hand.
- Stage status is not package closure. After all required stages pass, the human reviews the
  OpenSpec/review trail and changes that package's workflow metadata from `closure=pending` to
  `closure=closed` (and archives the OpenSpec change when appropriate). Downstream packages remain
  blocked until that explicit edit. If a conditional stage does not run, mark it `Status: skipped`.
- Every implementation and fix status must record its exact commit range before validation starts.
  Validators must use the pinned range, never infer scope from “most recent commits.”

**GPT-5.6 alternatives:** when Claude is unavailable or a Codex session is preferred, translate
the model label consistently: Fable 5 high/max → GPT-5.6 Sol `max` (`ultra` for security,
wire-protocol, or final adjudication); Opus 4.8 extended → GPT-5.6 Terra `high`–`xhigh` (Sol `high`
for architecture-heavy synthesis); Opus fast → Terra `medium`; Sonnet 5 high-thinking → Terra
`medium`–`high`; Sonnet medium/validation → Luna `high` or Terra `medium` when adversarial judgment
dominates. These are capability-equivalent recommendations, not context-window equivalence—split
work explicitly where an Opus 1M-context assignment relied on holding the whole repository view.

Status as of 2026-07-12: **WP1.1, WP1.2, WP1.4 are complete** (see each package's status lines).
**WP1.5 is complete and closed** — all five stages ran; round-2's one finding (V2-1) was confirmed
and fixed; dispositions in `openspec/changes/add-activation-semantics/reviews/validation-2.md`.
**WP1.3 is complete and closed** — all five stages ran; round-2's five findings (V2-1..V2-5) were
all confirmed and fixed in the Stage 5 pass (commits `75097ddf8`..`bb9d5cf9c`); dispositions in
the validation-2 report. The change was archived before validation ran, so WP1.3's review files live under
`openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/` — the Stage 3–5 prompts
below already point there. **WP1.6 is complete and closed** (round-2 fix pass `559a6c4ef`..`b8681fec8`; its three
reserved design questions live in `granville/docs/reviews/WP1.6-validation-2.md`). **WP2.1 is complete** —
fork-exit spike verdict **GO**, sanity-checked; see `granville/docs/FORK-EXIT-SPIKE.md`.
Consequences (decided 2026-07-11): **WP2.1b (fork exit)** was added — **net10.0-only**
(net8.0 support is dropped at fork exit; net8 EOLs Nov 2026) — and **WP2.2-2.3 was rewritten** from a
fork merge into a post-fork-exit dependency bump. Sequencing: **WP1.8 → WP2.1b → WP2.2-2.3**; WP1.8/WP1.9
carry a no-new-internal-APIs constraint so they shrink WP2.1b's surface instead of growing it.
**WP2.1b's implementation and two fix passes are complete, but it is not closed:** it requires the
new fresh final verification followed by the human OpenSpec closure/archive decision. **WP1.8
Stages 1–2 are complete; validation-1 found one confirmed Medium/High authorization/cleanup defect
plus lower-severity lifecycle findings, so Stage 3 is next.** WP1.9 waits for WP1.8 and WP1.3 to
close. WP2.2-2.3 waits for WP2.1b to close.

Tip: `granville/scripts/next-prompt.ps1` prints the highest-priority pending stage whose declared
dependencies have `closure=closed`. `-Launch` starts an interactive Codex session using the mapped
GPT-5.6 model/effort; add `-Claude` to launch Claude instead.

---
---

# WP1.1 · Generated invokables over the wire
<!-- workflow: priority=100; depends=none; closure=closed -->

`change-id: replace-method-dispatch-with-invokables` · D1+D2

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.1 / critical-review D1+D2: replace Granville RPC's ordinal
method-ID dispatch with Orleans' generated invokables serialized over the wire. Start
with an OpenSpec change proposal (`change-id: replace-method-dispatch-with-invokables`)
covering: new `RpcRequest` payload (serialized `IInvokable`, drop
`MethodId`/`ReturnTypeName`/custom `0xFF` framing), server-side `SetTarget`+`Invoke()`
dispatch replacing `MethodInfo.Invoke` (`src/Rpc/Orleans.Rpc.Server/RpcConnection.cs`),
deletion of `GetMethodId`/`GetMethodArguments` and the reflection workaround
(`src/Rpc/Orleans.Rpc.Client/Runtime/RpcGrainReferenceRuntime.cs`), retention of
session-isolation policy from `RpcSerializationSessionFactory`, and an
interface-manifest hash exchanged at handshake that fails loudly on contract mismatch.
Wait for my approval at the gate, then implement. Tests must cover: dispatch correctness
incl. overloads, contract-mismatch rejection, and a regression test proving an
interface-method insertion no longer misroutes calls. Verify end-to-end with the test
suite in `test/Rpc/`.
--

**Status: done.** Commits `22267a8c5`..`dedcd9788`.

---

## Stage 2 — Validate, round 1 (Opus 4.8, extended thinking)

Report path: `openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` items D1 and D2 and the OpenSpec change
`openspec/changes/replace-method-dispatch-with-invokables/` (proposal.md, design.md,
tasks.md, both spec.md files). Adversarially review commits `22267a8c5`..`dedcd9788`
against that spec. Your job is to find what's wrong, not to summarize what's right: hunt
for correctness bugs, race conditions, unwired options, behavior the spec promises but
the code doesn't deliver, and missing test coverage. Try overloaded methods,
generic-argument methods, and a client/server built from *different* versions of a
contract assembly. Build the solution, run the test suite under `test/Rpc/`, and write
at least two new tests that attempt to break the change. Report findings ranked by
severity; do not fix anything unless I ask. Save your full findings verbatim to
`openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-1.md`.
--

**Status: done.** Findings at the path above.

---

## Stage 3 — Fix pass, round 1 (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.1 (`replace-method-dispatch-with-invokables`). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (this package's entry and the fix loop),
the OpenSpec change `openspec/changes/replace-method-dispatch-with-invokables/`, and the
validator report at
`openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-1.md`. For
each finding, in order of severity: independently verify it before changing anything —
the validator can be wrong; reproduce the failure (write the failing test) or, if you
cannot, mark it disputed in the review file with your reasoning and move on. Fix
confirmed findings with tests; leave out-of-scope findings untouched but record them
(new issue file or ROADMAP note). Update
`openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-1.md` in
place with the disposition of every finding: fixed / rejected (why) / deferred (where
tracked). Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.
--

**Status: done.** Fix commits `d73d04297`..`926f3fe41`; dispositions in validation-1.md
(findings 1–5 fixed, 6 deferred to WP1.8, 7 rejected).

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, extended thinking)

Report path: `openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-2.md`

--
Fresh review. Read
`openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-1.md` (now
annotated with dispositions) and the fix commits (identify them yourself via `git log
--oneline` — look for a `Fix commits: <first-short-sha>..<last-short-sha>` line the fix
session should have prepended to the top of the review file; if that note is missing,
they're the most recent commits made since the prior review). For each original finding,
verify the claimed disposition: fixed items have a test and the test fails on the
pre-fix commit; rejected items' reasoning holds; deferred items are actually tracked.
Then check the fixes themselves for regressions, and do one more adversarial pass of
your own against `granville/docs/CRITICAL-REVIEW-2026-07.md` items D1+D2 and the
OpenSpec spec files, as if this were a first review. Report anything that doesn't hold
up; if all dispositions verify and no new issues appear, say so plainly. Save your full
findings verbatim to
`openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-2.md`.
--

**Status: done.** All round-1 dispositions verified; two new findings (N1 handshake fail-open
regression, N2 spec/streaming-path inconsistency) at the path above.

---

## Stage 5 — Fix pass, round 2 (Fable 5, high effort) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.1 (`replace-method-dispatch-with-invokables`), round 2 — this is the
last automated round before this goes to a human spec conversation, so be thorough. Read
`openspec/changes/replace-method-dispatch-with-invokables/reviews/validation-2.md` and
the disposition history in `validation-1.md`. For each round-2 finding: independently
verify before changing anything; reproduce with a failing test or mark disputed with
reasoning; fix confirmed findings with tests. Update `validation-2.md` in place with
dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told. If you find yourself disputing a finding for reasons similar to a
round-1 dispute, flag that explicitly in your summary — it may mean the spec itself
needs the human's input, not another fix.
--

**Status: done.** Fix commits `983527e90`..`69ff55f75`; both findings confirmed and fixed with
tests, none disputed. Change archived 2026-07-09 (`openspec archive`) — WP1.1 closed.

**If Stage 4's re-validation (round 2) still surfaces real, undisputed findings after Stage 5: stop.
Do not run a third automated round. Bring `validation-2.md` to a human conversation to resolve the
underlying spec ambiguity, then restart the loop from a corrected OpenSpec proposal.**

---
---

# WP1.2 · Wire `[RpcMethod(DeliveryMode)]`
<!-- workflow: priority=110; depends=WP1.1; closure=closed -->

`after WP1.1` · D3

## Stage 1 — Implement (Sonnet 5, high thinking)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.2 / D3: make `[RpcMethod(DeliveryMode=...)]` real. Resolve the
attribute from the invokable's method metadata (post-WP1.1 this is available at send
time), map to per-send delivery classes in both transports
(`src/Rpc/Orleans.Rpc.Transport.LiteNetLib/`, `.../Orleans.Rpc.Transport.Ruffles/`);
default unattributed methods to ReliableOrdered. Then audit every property on
`RpcTransportOptions` and related options classes: wire it or delete it — no
defined-but-unenforced settings may remain (D3 lists suspects: `MaxConcurrentRequests`,
`MaxRetryAttempts`, `RetryDelayMs`, `ReliableRetryCount`). Tests: a reliable-attributed
and unreliable-attributed method on one interface observably use different transport
channels (assert via transport-layer test hooks).
--

**Status: done.**

---

## Stage 2 — Validate, round 1 (Sonnet 5)

Report path: `granville/docs/reviews/WP1.2-validation-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item D3 and this package's spec/notes
in `granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP1.2 entry). Adversarially review
commits (identify them yourself via `git log --oneline` — they're the most recent
commits on this branch touching the relevant paths for this stage). Your job is to find
what's wrong, not to summarize what's right: hunt for correctness bugs, unwired options,
behavior the spec promises but the code doesn't deliver, and missing test coverage.
Specifically grep-gate that no options property on `RpcTransportOptions` or related
classes lacks a reader/consumer. Build the solution, run the test suite under
`test/Rpc/`, and write at least two new tests that attempt to break the change. Report
findings ranked by severity; do not fix anything unless I ask. Save your full findings
verbatim to `granville/docs/reviews/WP1.2-validation-1.md`.
--

**Status: done.** Findings at the path above.

---

## Stage 3 — Fix pass, round 1 (Sonnet 5) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.2 (delivery-mode wiring). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP1.2 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP1.2-validation-1.md`. For each finding, in order of
severity: independently verify it before changing anything — the validator can be wrong;
reproduce the failure (write the failing test) or, if you cannot, mark it disputed in
the review file with your reasoning and move on. Fix confirmed findings with tests;
leave out-of-scope findings untouched but record them. Update
`granville/docs/reviews/WP1.2-validation-1.md` in place with the disposition of every finding: fixed
/ rejected (why) / deferred (where tracked). Commit in logical chunks. Then prepend a
`Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short SHAs of the
commits you just made) to the top of the review file you just edited, so the next stage
can find them without being told.
--

**Status: done.** Dispositions in WP1.2-validation-1.md.

---

## Stage 4 — Re-validate, round 2 (Sonnet 5) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP1.2-validation-2.md`

--
Fresh review. Read `granville/docs/reviews/WP1.2-validation-1.md` (now annotated with dispositions)
and the fix commits (identify them yourself via `git log --oneline` — look for a `Fix
commits: <first-short-sha>..<last-short-sha>` line the fix session should have prepended
to the top of the review file; if that note is missing, they're the most recent commits
made since the prior review). For each original finding, verify the claimed disposition:
fixed items have a test and the test fails on the pre-fix commit; rejected items'
reasoning holds; deferred items are actually tracked. Then check the fixes themselves
for regressions, and do one more adversarial pass of your own against
`granville/docs/CRITICAL-REVIEW-2026-07.md` item D3 as if this were a first review.
Report anything that doesn't hold up; if all dispositions verify and no new issues
appear, say so plainly. Save your full findings verbatim to
`granville/docs/reviews/WP1.2-validation-2.md`.
--

**Status: done.** Round-2 dispositions recorded in WP1.2-validation-2.md.

---

## Stage 5 — Fix pass, round 2 (Sonnet 5) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.2, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough. Read `granville/docs/reviews/WP1.2-validation-2.md` and the
disposition history in `WP1.2-validation-1.md`. For each round-2 finding: independently verify
before changing anything; reproduce with a failing test or mark disputed with reasoning;
fix confirmed findings with tests. Update `granville/docs/reviews/WP1.2-validation-2.md` in place
with dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.
--

**Status: done — WP1.2 closed** (see WP1.2-validation-2.md dispositions).

**If round 2 still surfaces real, undisputed findings: stop. Bring `WP1.2-validation-2.md` to a human
conversation rather than running a third round.**

---
---

# WP1.4 · Transport hardening
<!-- workflow: priority=90; depends=none; closure=closed -->

`independent — can start immediately` · D8

## Stage 1 — Implement (Sonnet 5, high thinking)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.4 / D8 in `src/Rpc/Orleans.Rpc.Transport.LiteNetLib/` and
`.../Ruffles/`: (1) replace the `Task.Run` + `Task.Delay(15)` poll loop with
event-driven receive (LiteNetLib supports this natively; match the pattern in Ruffles as
closely as its API allows); (2) eliminate hot-path allocations — no `ToArray()` per
send, no `new byte[]` per receive; use `ArrayPool`/pooled writers end-to-end; (3) make
peer state thread-safe (today plain Dictionaries are mutated on the poll thread and read
from senders); (4) key server-side peers by full endpoint or connection id, never IP
alone (NAT collision bug, D8); (5) remove per-call LogDebug/LogTrace from send/receive
paths (keep them behind IsEnabled guards only where diagnostic value is high); (6)
replace `async void` receive dispatch with a bounded dispatch path. Add a stress test: N
concurrent clients exchanging messages while connections churn, run under the existing
test tree.
--

**Status: done.** Commits `4d280237d`..`779b56c92`. LiteNetLib is event-driven
(`UnsyncedEvents`), pooled, endpoint-keyed; Ruffles mirrored as far as its API allows, but a
defect inside Ruffles v11.1.9 (`ReliableOrderedChannel` resend throws on large messages) blocks
the RPC handshake — documented, stress test skipped for Ruffles.

---

## Stage 2 — Validate, round 1 (Opus 4.8, extended thinking)

Report path: `granville/docs/reviews/WP1.4-validation-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item D8. Adversarially review commits
(identify them yourself via `git log --oneline` — they're the most recent commits on
this branch touching the relevant paths for this stage) in
`src/Rpc/Orleans.Rpc.Transport.LiteNetLib/` and `.../Ruffles/` — this is a concurrency
hardening change, so do a field-by-field review: for every mutable field touched by more
than one logical thread (poll/receive thread vs sender threads), confirm the
synchronization is actually correct, not just present. Hunt for races, allocation
regressions that crept back in, and unbounded queues. Build the solution, run the test
suite under `test/Rpc/` including the new stress test repeatedly (at least 5 runs, watch
for flakiness), and write at least two new tests that attempt to break the change (e.g.
connection churn under load, peer identity collision from the same IP different ports).
Report findings ranked by severity; do not fix anything unless I ask. Save your full
findings verbatim to `granville/docs/reviews/WP1.4-validation-1.md`.
--

**Status: done.** Five findings (one real LOW-MEDIUM concurrency defect: torn read of
`_serverPeer` in the client send path; the rest latent/informational). Findings at the path above.

---

## Stage 3 — Fix pass, round 1 (Sonnet 5) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.4 (transport hardening). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP1.4 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP1.4-validation-1.md`. For each finding, in order of
severity: independently verify it before changing anything — the validator can be wrong;
reproduce the failure (write the failing test, or for races, a repeated stress run that
demonstrates it) or, if you cannot, mark it disputed in the review file with your
reasoning and move on. Fix confirmed findings with tests. Update
`granville/docs/reviews/WP1.4-validation-1.md` in place with the disposition of every finding: fixed
/ rejected (why) / deferred (where tracked). Commit in logical chunks. Then prepend a
`Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short SHAs of the
commits you just made) to the top of the review file you just edited, so the next stage
can find them without being told.
--

**Status: done.** Fix commits `ad5e0f236`..`8f2958447`; all five findings confirmed and fixed
with tests (Finding 2's suggested fix was itself corrected — `NetPeer` inherits endpoint-only
`Equals`, so removal uses `ReferenceEquals`). Dispositions in WP1.4-validation-1.md.

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, extended thinking) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP1.4-validation-2.md`

--
Fresh review. Read `granville/docs/reviews/WP1.4-validation-1.md` (now annotated with dispositions)
and the fix commits (identify them yourself via `git log --oneline` — look for a `Fix
commits: <first-short-sha>..<last-short-sha>` line the fix session should have prepended
to the top of the review file; if that note is missing, they're the most recent commits
made since the prior review). For each original finding, verify the claimed disposition:
fixed items have a test (or repeated stress-run evidence for races) and demonstrably
fail on the pre-fix commit; rejected items' reasoning holds; deferred items are actually
tracked. Then check the fixes themselves for regressions, and do one more field-by-field
concurrency pass of your own as if this were a first review. Report anything that
doesn't hold up; if all dispositions verify and no new issues appear, say so plainly.
Save your full findings verbatim to `granville/docs/reviews/WP1.4-validation-2.md`.
--

**Status: done — clean.** All five round-1 dispositions verified (including pre-fix repro of
Finding 1 and empirical confirmation that the `ReferenceEquals` correction was necessary). No
new real issues; two non-blocking notes recorded in WP1.4-validation-2.md (pre-existing torn read of
`_netManager` in the client-mode send path, and two wording imprecisions in dispositions).
**Stage 5 skipped — not needed. WP1.4 closed.**

---

## Stage 5 — Fix pass, round 2 (Sonnet 5) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.4, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough, especially on any remaining concurrency
finding. Read `granville/docs/reviews/WP1.4-validation-2.md` and the disposition history in
`WP1.4-validation-1.md`. For each round-2 finding: independently verify before changing anything;
reproduce with a failing test/stress run or mark disputed with reasoning; fix confirmed
findings with tests. Update `granville/docs/reviews/WP1.4-validation-2.md` in place with
dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.
--

**Status: skipped — not needed.** Round-2 re-validation came back clean; WP1.4 closed.

**If round 2 still surfaces real, undisputed findings: stop. Bring `WP1.4-validation-2.md` to a human
conversation rather than running a third round.**

---
---

# WP1.3 · Reconnection
<!-- workflow: priority=120; depends=WP1.4; closure=closed -->

`change-id: add-client-reconnection` · `after WP1.4` · D4

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.3 / D4: connection resilience for Granville RPC clients. OpenSpec
proposal first (`change-id: add-client-reconnection`) defining semantics precisely:
reconnect with exponential backoff + jitter; fate of in-flight requests (fail-fast vs
retry — pick fail-fast with a clear exception type, document why);
observer/async-enumerable re-registration; connection-state event model
(`Connecting/Connected/Reconnecting/Failed`) exposed to consumers; interaction with
zone-aware multi-connection management in `RpcConnectionManager`. Requirements source:
the hand-rolled logic in
`granville/samples/Rpc/Shooter.Client.Common/GranvilleRpcGameClientService.cs`
(watchdogs, health monitoring, pre-established connections) — extract what it *needed*,
implement it properly in the framework, and note in the proposal which parts of that
file become deletable. Gate, implement, test: kill/restart a test server mid-traffic and
assert recovery; drop UDP traffic and assert state transitions.
--

**Status: done.** Commits `cf428ea38`..`2156db20f`; change archived (`88da2fb29`) to
`openspec/changes/archive/2026-07-10-add-client-reconnection/`, spec published at
`openspec/specs/rpc-client-resilience/spec.md`. Consumer guide:
`src/Rpc/docs/CONNECTION-RESILIENCE.md`.

---

## Stage 2 — Validate, round 1 (Opus 4.8, extended thinking)

Report path: `openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item D4 and the OpenSpec change
`openspec/changes/add-client-reconnection/`. Adversarially review commits (identify them
yourself via `git log --oneline` — they're the most recent commits on this branch
touching the relevant paths for this stage) against that spec. Your job is to find
what's wrong, not to summarize what's right: hunt for correctness bugs, race conditions,
unwired options, behavior the spec promises but the code doesn't deliver, and missing
test coverage. Script chaos scenarios beyond the shipped tests: server restart mid-call,
server port change, half-open connections, reconnect storms (many clients reconnecting
at once), and a reconnect that races an in-flight observer re-registration. Build the
solution, run the test suite under `test/Rpc/`, and write at least two new tests that
attempt to break the change. Report findings ranked by severity; do not fix anything
unless I ask. Save your full findings verbatim to
`openspec/changes/add-client-reconnection/reviews/validation-1.md`.
--

**Status: done.** 15 findings (H1–H3, M1–M6, L1–L6) at
`openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-1.md` (archive
path — the change was archived before the review ran). The report and the 3 deliberately-failing
adversarial tests (`test/Rpc/Orleans.Rpc.Tests/ReconnectionAdversarialTests.cs`) were left
**untracked** — Stage 3 commits them along with the fixes.

---

## Stage 3 — Fix pass, round 1 (Fable 5, high effort) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.3 (`add-client-reconnection`). The change is already archived, so read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP1.3 entry and the fix loop), the
archived OpenSpec change `openspec/changes/archive/2026-07-10-add-client-reconnection/`
plus the published spec `openspec/specs/rpc-client-resilience/spec.md`, and the
validator report at
`openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-1.md`.
The report and the validator's adversarial tests
(`test/Rpc/Orleans.Rpc.Tests/ReconnectionAdversarialTests.cs`, 3 tests that currently
fail by design) are untracked in the working tree — commit them as part of this pass
(report first, tests with the fixes that turn them green). For each finding, in order of
severity: independently verify it before changing anything — the validator can be wrong;
reproduce the failure (write or use the failing test) or, if you cannot, mark it
disputed in the review file with your reasoning and move on. Fix confirmed findings with
tests; leave out-of-scope findings untouched but record them (new issue file or ROADMAP
note). If a fix changes promised behavior, update the published spec and
`src/Rpc/docs/CONNECTION-RESILIENCE.md` to match. Update the review file in place with
the disposition of every finding: fixed / rejected (why) / deferred (where tracked).
Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.
--

**Status: done.** Fix commits `e1dd8ef82`..`d6c2eddff` (report committed first as
`5ccc9d475`, dispositions as `edb08c9a1`). H1, H2, M1–M4, L1–L3, L5, L6 fixed — the three
adversarial tests committed green plus new `ReconnectionPolicyUnitTests` (option validation,
backoff NaN saturation, stale-zone pruning); H3+L4 deferred to WP1.8 (spec requirement
struck until the streaming path is wired); M5/M6 deferred to new ROADMAP 1.3b. Post-fix:
Orleans.Rpc.Tests 110 passed / 1 pre-existing skip; Security 12/12. Dispositions inline in
validation-1.md.

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, extended thinking) — only if Stage 3 ran

Report path: `openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-2.md`

--
Fresh review. Read
`openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-1.md`
(now annotated with dispositions) and the fix commits (identify them yourself via `git
log --oneline` — look for a `Fix commits: <first-short-sha>..<last-short-sha>` line the
fix session should have prepended to the top of the review file; if that note is
missing, they're the most recent commits made since the prior review). For each original
finding, verify the claimed disposition: fixed items have a test and the test fails on
the pre-fix commit; rejected items' reasoning holds; deferred items are actually
tracked. Then check the fixes themselves for regressions, and run your own fresh round
of chaos scenarios as if this were a first review. Report anything that doesn't hold up;
if all dispositions verify and no new issues appear, say so plainly. Save your full
findings verbatim to
`openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-2.md`.
--

**Status: done.** All 16 round-1 dispositions verified, no regressions; 4 new findings —
V2-1 (Medium-High: after `Failed`, a zone-targeted request is silently executed by a different
zone's server — same misrouting M4 fixed for the reconnect window), V2-2 (rejected transport
connect reported as success), V2-3 (`Connected` event raised outside the state lock), V2-4
(`StopAsync` bounded wait ignores its token). Report at the path above; the report and the
reviewer's 4 new test files (`ZoneRetentionTests.cs`, `FreshChaosProbes.cs`,
`ReconnectionLossDuringAttemptTests.cs`, `ShutdownLatencyProbes.cs`) were left **untracked** —
Stage 5 commits them. Stage 5 IS needed (V2-1 confirmed).

---

## Stage 5 — Fix pass, round 2 (Fable 5, high effort) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.3, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough. Read
`openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-2.md`
and the disposition history in `validation-1.md` (same directory). The validation-2
report and the reviewer's new test files
(`test/Rpc/Orleans.Rpc.Tests/{ZoneRetentionTests,FreshChaosProbes,ReconnectionLossDuringAttemptTests,ShutdownLatencyProbes}.cs`)
are untracked in the working tree — commit them as part of this pass. For each round-2
finding: independently verify before
changing anything; reproduce with a failing test or mark disputed with reasoning; fix
confirmed findings with tests. Update `validation-2.md` in place with dispositions.
Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** All five round-2 findings verified and fixed (commits `75097ddf8`..`bb9d5cf9c`; none disputed): V2-1 typed `RpcZoneUnavailableException` + new spec requirement, V2-2 typed rejected-connect failure, V2-3 per-server ordered event delivery, V2-4 stop-token flow + linked stopping CTS, V2-5 zone-mapping trap removal; reviewer's 4 test files committed (V2-1/V2-2 tests tightened); suite 120/120 + security 12/12; dispositions in `validation-2.md`.

**If round 2 still surfaces real, undisputed findings: stop. Bring `validation-2.md` to a human
conversation rather than running a third round.**

---
---

# WP1.5 · Turn-based execution + lifecycle + eviction
<!-- workflow: priority=120; depends=WP1.1; closure=closed -->

`change-id: add-activation-semantics` · D5

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.5 / D5. OpenSpec proposal (`change-id: add-activation-semantics`)
covering: (1) per-activation serial execution — requests to one grain activation execute
one turn at a time (lightweight work-queue per activation in
`RpcCatalog`/`SimpleRpcGrainContext`, `src/Rpc/Orleans.Rpc.Server/`), with `[Reentrant]`
(or an RPC-specific attribute) opting out; (2) grain lifecycle —
`OnActivateAsync`/`OnDeactivateAsync` actually invoked (today
`SimpleRpcGrainContext.Activate/Deactivate` are no-ops); (3) idle activation eviction
with configurable timeout (today `RpcCatalog._activations` grows forever). Follow
Orleans' semantics as the reference (per CLAUDE.md: follow Orleans' pattern unless
there's a good reason not to) but keep the implementation minimal — no full scheduler
port. Tests: interleaving test proving serial turns (two slow calls to one activation
never overlap), lifecycle hook invocation, eviction under idle + non-eviction under
load.
--

**Status: done.** Commits `45739741a`..`593f4d1ef`. Consumer guide:
`src/Rpc/docs/ACTIVATION-SEMANTICS.md`; WP1.5 marked done, 1.2b test-timing item closed.

---

## Stage 2 — Validate, round 1 (Opus 4.8, extended thinking)

Report path: `openspec/changes/add-activation-semantics/reviews/validation-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item D5 and the OpenSpec change
`openspec/changes/add-activation-semantics/`. Adversarially review commits (identify
them yourself via `git log --oneline` — they're the most recent commits on this branch
touching the relevant paths for this stage) against that spec — this is a
concurrency-semantics change, so race-hunt the queue implementation specifically: verify
an awaited `Task.Delay` (or any genuinely async continuation) inside a grain method does
not deadlock the activation queue or block other activations; check eviction races
against in-flight requests (evicting mid-call, evicting while a request is queued);
check `[Reentrant]` opt-out actually allows concurrent execution and non-opted-in grains
never do. Build the solution, run the test suite under `test/Rpc/`, and write at least
two new tests that attempt to break the change. Report findings ranked by severity; do
not fix anything unless I ask. Save your full findings verbatim to
`openspec/changes/add-activation-semantics/reviews/validation-1.md`.
--

**Status: done.** Findings at the path above.

---

## Stage 3 — Fix pass, round 1 (Fable 5, high effort) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.5 (`add-activation-semantics`). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP1.5 entry and the fix loop), the
OpenSpec change `openspec/changes/add-activation-semantics/`, and the validator report
at `openspec/changes/add-activation-semantics/reviews/validation-1.md`. For each
finding, in order of severity: independently verify it before changing anything — the
validator can be wrong; reproduce the failure (write the failing test) or, if you
cannot, mark it disputed in the review file with your reasoning and move on. Fix
confirmed findings with tests; leave out-of-scope findings untouched but record them.
Update `openspec/changes/add-activation-semantics/reviews/validation-1.md` in place with
the disposition of every finding: fixed / rejected (why) / deferred (where tracked).
Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.
--

**Status: done.** Fix commits `4eea4bdd7`..`50f50cad3` (F1 confirmed and fixed — in-flight turns
are never abandoned on deactivation); dispositions in validation-1.md.

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, extended thinking) — only if Stage 3 ran

Report path: `openspec/changes/add-activation-semantics/reviews/validation-2.md`

--
Fresh review. Read `openspec/changes/add-activation-semantics/reviews/validation-1.md`
(now annotated with dispositions) and the fix commits (identify them yourself via `git
log --oneline` — look for a `Fix commits: <first-short-sha>..<last-short-sha>` line the
fix session should have prepended to the top of the review file; if that note is
missing, they're the most recent commits made since the prior review). For each original
finding, verify the claimed disposition: fixed items have a test and the test fails on
the pre-fix commit; rejected items' reasoning holds; deferred items are actually
tracked. Then check the fixes themselves for regressions, and do one more race-hunting
pass of your own against the activation queue as if this were a first review. Report
anything that doesn't hold up; if all dispositions verify and no new issues appear, say
so plainly. Save your full findings verbatim to
`openspec/changes/add-activation-semantics/reviews/validation-2.md`.
--

**Status: done.** All round-1 dispositions verified; one new confirmed finding (V2-1: successor
activation could start before a non-cooperative `OnDeactivateAsync` finished) plus a latent F3
note. Findings at the path above.

---

## Stage 5 — Fix pass, round 2 (Fable 5, high effort) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.5, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough, especially on any remaining concurrency
finding. Read `openspec/changes/add-activation-semantics/reviews/validation-2.md` and
the disposition history in `validation-1.md`. For each round-2 finding: independently
verify before changing anything; reproduce with a failing test or mark disputed with
reasoning; fix confirmed findings with tests. Update `validation-2.md` in place with
dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.
--

**Status: done.** Fix commits `4173c7b62`..`49f9827ec` (V2-1 confirmed and fixed — the
deactivation hook is now awaited unboundedly past the budget, like the drain; F3 latent note
hardened); dispositions recorded in `239095aba`. **WP1.5 closed** — the change under
`openspec/changes/add-activation-semantics/` is ready to `openspec archive`.

**If round 2 still surfaces real, undisputed findings: stop. Bring `validation-2.md` to a human
conversation rather than running a third round.**

---
---

# WP1.6 · De-Shooter the framework
<!-- workflow: priority=80; depends=none; closure=closed -->

`independent — do early` · D6

## Stage 1 — Implement (Sonnet 5, medium thinking)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.6 / D6: remove all `Shooter.*` knowledge from `/src/Rpc/`. Known
sites: `RpcServer.HandleHandshake` reflectively probing
`Shooter.ActionServer.Simulation.IWorldSimulation` for zone id; convention fallbacks in
`OutsideRpcClient` (~line 888) and `RpcGrainReferenceRuntime.Cast` (~line 199) — grep
for more. Replace zone detection with an `IZoneProvider` abstraction the host registers
(server advertises zone metadata in the handshake ack); implement it in
`Shooter.ActionServer` app code. Also fix `RpcClientMultiplexer` sync-over-async
(`GetAwaiter().GetResult()` on routing paths) with proper async flow. Gate: `grep -ri
shooter src/Rpc/` returns nothing; Shooter sample still builds and zone routing still
works.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Removed the `IWorldSimulation`/`Shooter.*` reflection and string-convention
fallbacks from `RpcServer`, `RpcGrainReferenceActivatorProvider`, `GranvilleRpcProvider`, and
`RpcGrainReferenceRuntime` (zone assignment now flows solely through the pre-existing
`IZoneAwareRpcServer` abstraction, already implemented by Shooter's `ZoneAwareRpcServerAdapter`);
deleted the dead, sample-specific `ShooterZoneDetectionStrategy`; fixed `RpcClientMultiplexer`'s
sync-over-async by adding real async server-selection/connection paths (`GetGrainAsync`) and
making the sync `GetGrain` overloads fail fast instead of blocking a thread when routing or
connecting would actually be asynchronous. `grep -ri shooter src/Rpc --include=*.cs` returns
nothing (docs under `src/Rpc/docs/` still reference Shooter as the validating sample, left as-is).
Verified: `Orleans.Rpc.Client`/`Orleans.Rpc.Server` build clean; full `test/Rpc` suite passes
(120/121, 1 pre-existing Ruffles skip) including `ZoneRetentionTests`; rebuilt the Granville
Orleans + RPC NuGet packages and confirmed `Shooter.ActionServer` and `Shooter.Client` build and
restore against them (`Shooter.Silo` could not be rebuilt in this environment — its
`Microsoft.Orleans.*` shim packages need the type-forwarding generator, which requires a .NET 8
runtime not installed here; unrelated to this change).

---

## Stage 2 — Validate, round 1 (Sonnet 5)

Report path: `granville/docs/reviews/WP1.6-validation-1.md`

Report path: `granville/docs/reviews/WP1.6-validation-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item D6. Adversarially review commits
(identify them yourself via `git log --oneline` — they're the most recent commits on
this branch touching the relevant paths for this stage). Confirm `grep -ri shooter
src/Rpc/` truly returns nothing (no renamed-but-still-coupled conventions). Build the
Shooter sample and, using the `sh:start` skill or `rl.sh`, run the AppHost briefly and
confirm zone assignment still functions end to end — capture what you observed. Hunt for
correctness bugs, remaining sync-over-async in the multiplexer, and missing test
coverage for `IZoneProvider`. Build the solution, run the test suite under `test/Rpc/`,
and write at least two new tests that attempt to break the change. Report findings
ranked by severity; do not fix anything unless I ask. Save your full findings verbatim
to `granville/docs/reviews/WP1.6-validation-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Shooter-code removal and zone-handshake path confirmed clean (build + full
`test/Rpc` suite, 124/125 with 4 new multiplexer tests added); found 1 HIGH pre-existing bug
(`RpcClientMultiplexer` can never actually connect — no transport ever selected) plus 2 MEDIUM
scope gaps (typed-key `GetGrainAsync` overloads missing; multiplexer had zero test coverage) —
findings in `granville/docs/reviews/WP1.6-validation-1.md`. **Update:** after .NET 8/9 SDKs were installed,
Shooter.Silo/AppHost built and a live Silo→ActionServer→Bot run directly confirmed zone assignment
end to end through the rewritten `IZoneAwareRpcServer` handshake path (see report). Proceeding to
Stage 3.

---

## Stage 3 — Fix pass, round 1 (Sonnet 5) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.6 (de-Shooter the framework). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP1.6 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP1.6-validation-1.md`. For each finding, in order of
severity: independently verify it before changing anything — the validator can be wrong;
reproduce the failure (write the failing test) or, if you cannot, mark it disputed in
the review file with your reasoning and move on. Fix confirmed findings with tests.
Update `granville/docs/reviews/WP1.6-validation-1.md` in place with the disposition of every
finding: fixed / rejected (why) / deferred (where tracked). Commit in logical chunks.
Then prepend a `Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short
SHAs of the commits you just made) to the top of the review file you just edited, so the
next stage can find them without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Fix commits `50948e335`..`ea6588b36`; all six findings verified, none disputed:
F1 (HIGH) confirmed and fixed — the multiplexer never selected a transport for its per-server
clients, so it could not connect at all; `RpcClientMultiplexerOptions.ConfigureClient` now supplies
it (missing → actionable error), and a new test drives a real connect + round-trip call against a
live LiteNetLib server. F2 fixed (`GetGrainAsync` for all five typed-key shapes), F3 fixed
(multiplexer coverage 0 → 5 tests), F4 fixed (stale `ShooterZoneDetectionStrategy` doc snippets),
F6 fixed (`IAsyncDisposable`), F5 informational/no action. Suite: 125 passed, 1 pre-existing skip,
0 failed. Dispositions in `granville/docs/reviews/WP1.6-validation-1.md`.

---

## Stage 4 — Re-validate, round 2 (Sonnet 5) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP1.6-validation-2.md`

--
Fresh review. Read `granville/docs/reviews/WP1.6-validation-1.md` (now annotated with dispositions)
and the fix commits (identify them yourself via `git log --oneline` — look for a `Fix
commits: <first-short-sha>..<last-short-sha>` line the fix session should have prepended
to the top of the review file; if that note is missing, they're the most recent commits
made since the prior review). For each original finding, verify the claimed disposition:
fixed items have a test and the test fails on the pre-fix commit; rejected items'
reasoning holds; deferred items are actually tracked. Then check the fixes themselves
for regressions, re-run the Shooter zone-routing check, and do one more adversarial pass
as if this were a first review. Report anything that doesn't hold up; if all
dispositions verify and no new issues appear, say so plainly. Save your full findings
verbatim to `granville/docs/reviews/WP1.6-validation-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** All six WP1.6-validation-1 dispositions verify (F1/F2 tests confirmed to fail on pre-fix code via surgical reversion); zone routing reproduces end to end; one MEDIUM new finding (N1: fix ships only in source — Artifacts feed still has the pre-fix multiplexer under the same version 9.1.2.203) plus four LOW/INFO residuals — Stage 5 warranted.

---

## Stage 5 — Fix pass, round 2 (Sonnet 5) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.6, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough. Read `granville/docs/reviews/WP1.6-validation-2.md` and the
disposition history in `WP1.6-validation-1.md`. For each round-2 finding: independently verify
before changing anything; reproduce with a failing test or mark disputed with reasoning;
fix confirmed findings with tests. Update `granville/docs/reviews/WP1.6-validation-2.md` in place
with dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** All five WP1.6-validation-2 findings fixed, none disputed or deferred (559a6c4ef..b8681fec8): packages rebuilt as 9.1.2.204 so the multiplexer fix actually ships (N1); N2's bot-HTTPS failure root-caused past the review to a real AppHost bug (generic-host Bot never got DOTNET_ENVIRONMENT, so its dev-cert bypass never activated) and fixed — the full four-zone AppHost run including the bot handshake now reproduces; async counterparts added for the untyped GetGrain shapes with an unscoped guard (N3); ConfigureClient validated at construction (N4); dead IServiceProvider removed — breaking ctor change (N5). test/Rpc 128 passed / 1 skipped / 0 failed, each new guard confirmed to fail on pre-fix code. Three design questions left for the human spec conversation (see WP1.6-validation-2.md's closing section).

**If round 2 still surfaces real, undisputed findings: stop. Bring `WP1.6-validation-2.md` to a human
conversation rather than running a third round.**

---
---

# WP2.1 · UnsafeAccessor fork-exit spike
<!-- workflow: priority=130; depends=WP1.1; closure=closed -->

`research spike — no production code` · D10

## Stage 1 — Research (Fable 5, max effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first.

Research spike, WP2.1 / D10 — no production code. Question: can Granville RPC's
remaining Orleans-internal access (post-WP1.1 surface; enumerate it first by grepping
`src/Rpc/` for the types listed in D10/the fork-machinery analysis:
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

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** GO verdict: accessors alone insufficient — ~80% of the internal surface is implement/subclass + copied DI blocks needing restructure onto public APIs; irreducible remainder (`RuntimeContext` et al.) verified reachable via `UnsafeAccessorType` (net10) / reflection (net8) against stock 9.1.2 and 10.2.1; findings in `FORK-EXIT-SPIKE.md`, probe at `granville/test/fork-exit-spike/`, est. 8–13 d for the exit.

---

## Stage 2 — Sanity-check (Opus 4.8, fast mode)

--
Read `granville/docs/FORK-EXIT-SPIKE.md` and skim the prototype under `granville/test/`.
This is a sanity read, not an adversarial review: confirm the prototype actually
compiles and runs as claimed, check the go/no-go recommendation isn't overclaiming (e.g.
claiming a TFM or runtime capability that doesn't actually exist yet, or glossing over
an API that turned out unreachable), and confirm the effort estimate for the migration
outline is plausible given what WP3.3 (build machinery consolidation) and WP2.2-2.3 (Orleans
10 bump) will need to do with this result. Report plainly: does the doc's conclusion
hold up? No file output needed — a direct response is fine unless you find something
worth recording, in which case append it to `granville/docs/FORK-EXIT-SPIKE.md` under a
"Sanity-check notes" section.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** GO verdict holds — probe re-run reproduces the full Appendix A matrix green and no capability is overclaimed; recorded three qualifications in `FORK-EXIT-SPIKE.md` § Sanity-check notes (probe covers only Orleans.Core, not Orleans.Runtime; the 2–4 d "package flip" step is WP3.3's scope, not additive; WP2.2-2.3's fork-merge plan conflicts with the recommended de-internalize-first sequencing and fork-exit doesn't remove the ArcBuffer break surface).

*(No fix/re-validate rounds for this package — it's a research deliverable, not shipped code. If
the sanity check disagrees with the conclusion, resolve it directly with the human rather than
looping.)*

---
---

# WP2.1b · Fork exit — de-internalize Orleans access (net10.0-only)
<!-- workflow: priority=20; depends=WP1.8; closure=closed -->

`change-id: exit-orleans-fork` · `after WP1.8; before WP2.2-2.3` · D10, D11 · added 2026-07-11

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/FORK-EXIT-SPIKE.md` (including its
"Sanity-check notes" section), `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: Granville RPC uses keyed DI ("rpc") to coexist with
Orleans; prefer PowerShell scripts (`#!/usr/bin/env pwsh`); commit in logical chunks
with conventional messages. Definition of done: code + tests passing + a short summary
of what changed and what you verified.

Implement WP2.1b: exit the Orleans fork. Make `src/Rpc/` build and run against
stock `Microsoft.Orleans.*` 9.1.2 NuGet packages from nuget.org, per the GO plan in
FORK-EXIT-SPIKE.md. Decisions already made (2026-07-11): target **net10.0 only** — do
NOT multi-target net8.0 and do NOT write reflection fallbacks; `[UnsafeAccessorType]`
accessors are the only internal-access mechanism. OpenSpec proposal first
(`change-id: exit-orleans-fork`). Scope, following the spike doc's migration outline:
(1) FIRST, extend the probe in `granville/test/fork-exit-spike/` to load
`Microsoft.Orleans.Runtime` and verify `GrainVersionManifest.GetLocalVersion` — the one
☑-not-✅ row (see Sanity-check notes: accessors resolve through the requesting
assembly's ALC/TPA, so this must be probed, not assumed); if it fails, reimplement it
from public `GrainManifest` properties instead of shimming. (2) De-internalize the P1
surface: reimplement `RpcGrainFactory : IGrainFactory` (public) over public
`GrainReferenceActivator` + `GrainInterfaceTypeToGrainTypeResolver`; reimplement
`RpcProvider` as a lookup built from public `TypeManifestOptions.InterfaceProxies`;
reimplement `RpcManifestProvider` from public `IGrainPropertiesProvider` /
`IGrainInterfacePropertiesProvider` sets; drop the `IRuntimeClient` /
`IInternalGrainFactory` / `IInternalClusterClient` implementations — public
`IClusterClient` is the real contract. (3) Audit the ~20 DI registrations copied from
Orleans' internal service defaults: delete or replace each on public APIs — do not
blanket-register internal types via reflection. (4) Eliminate the remaining
accessor-impossible internals: `InterfaceToImplementationMappingCache` (nested struct)
and internal `AsyncEnumerable<T>` (closed generic) — coordinate with what WP1.8 already
reworked; the streaming path should no longer need either (use own types or
`System.Threading.Channels`). (5) Add one small `OrleansInternals` static class using
`[UnsafeAccessorType]` for the irreducible remainder — `RuntimeContext`
`SetExecutionContext`/`ResetExecutionContext`/`Current`, plus anything that genuinely
survives steps 1–4 — with a startup self-check that fails loudly (clear exception
naming the missing member) if a future Orleans release breaks a binding. Prefer
eliminating an access over shimming it (e.g. replace the `GrainReference.Runtime`
identity check with `reference is RpcGrainReference`). (6) Flip `src/Rpc/` and
`test/Rpc/` package/project references to stock `Microsoft.Orleans.*` 9.1.2 and prove
it: the full `test/Rpc/` suite green against stock packages. Do NOT delete the fork
build machinery, shims, or repoint samples — that is WP3.3 (WP3.3) scope; the
forked build must keep working until WP3.3 retires it. Budget guide: ~6–9 focused days
per the spike (WP3.3 overlap removed); if the DI audit or a reimplementation balloons
well past that, stop and write up why instead of forcing it. Gate, implement, test.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** `src/Rpc`+`test/Rpc` build and pass against stock `Microsoft.Orleans.*` 9.1.2 from nuget.org, net10.0-only, zero IVT (suite 126 passed / 1 skipped on both flavors — the 2 reconnection failures are pre-existing env-timing failures on unmodified main): probe extended first (`GetLocalVersion` + Orleans.Runtime ALC row now ✅ against 9.1.2 and 10.2.1); P1 reimplemented on public APIs; all ~20 internal DI registrations deleted/replaced (one deletion — `DefaultGrainTypeOptionsProvider` — turned out load-bearing for handshake contract validation and became the RPC-owned `RpcClientGrainTypeOptionsProvider`, caught by the suite); mapping cache + `AsyncEnumerable<T>` replaced with own types; `OrleansInternals` (`RuntimeContext` accessors) + loud startup self-check; fork pipeline retained via `-p:UseGranvilleOrleans=true` (packaging verified to scratch — do NOT rebuild the `9.1.2.204` feed packages until WP3.3 bumps the revision and the Shooter TFM, since Granville.Rpc assets are now net10.0-only). Commits `404b33974`..`f69d4bf01` + docs; change `exit-orleans-fork` validated `--strict`.

---

## Stage 2 — Validate, round 1 (Opus 4.8, extended thinking)

Report path: `openspec/changes/exit-orleans-fork/reviews/validation-1.md`

--
Adversarial review of the fork-exit implementation (WP2.1b, OpenSpec change
`exit-orleans-fork`). Read the change, `granville/docs/FORK-EXIT-SPIKE.md` (including
its Sanity-check notes), and the implementation commits (find them via
`git log --oneline`). Verify claims, don't trust them: (1) run a Roslyn
`GetDiagnostics()` compile of `src/Rpc/` against stock `Microsoft.Orleans.*` packages —
plain `csc`/`dotnet build` stops before method-body binding when declaration errors
exist and silently misses ~40% of violations (spike methodology, Appendix); the only
permitted internal access is inside the `OrleansInternals` shim. (2) Run the full
`test/Rpc/` suite against stock packages AND against the still-working forked build —
behavior parity, no newly skipped tests. (3) Prove the startup self-check fails loudly:
locally sabotage an accessor binding name and confirm the failure mode is a clear
exception at startup, not a latent `MissingMethodException` mid-request. (4) Check the
reimplemented `RpcGrainFactory`/`RpcProvider`/`RpcManifestProvider` for semantic drift
against the Orleans originals they replaced (proxy selection, manifest contents,
grain-id addressing, version stamping). (5) Check the DI audit didn't drop a
registration something resolves lazily at runtime. (6) Confirm net10.0-only: no net8
TFMs or reflection fallbacks remain. Rank findings by severity; do not fix anything
unless I ask. Save your full findings verbatim to
`openspec/changes/exit-orleans-fork/reviews/validation-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Mechanism verified (Roslyn 0 errors on stock 9.1.2 with a positive control; suite 128/0/1 on both flavors; sabotaged accessor fails loudly at startup; net10.0-only) but parity is not — 11 findings in `validation-1.md`, 3 High: `"Rpc"`-in-the-name is now a fatal undocumented contract (proven), `GrainCancellationToken` throws via the lazily-activated Orleans codec the DI audit missed (proven), and both package flavors ship as `Granville.Rpc.* 9.1.2.204`.

---

## Stage 3 — Fix pass, round 1 (Fable 5, high effort) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/FORK-EXIT-SPIKE.md`, and `CLAUDE.md` first.
Constraints: Granville RPC uses keyed DI ("rpc"); net10.0-only (no net8 fallbacks);
prefer PowerShell scripts (`#!/usr/bin/env pwsh`); commit in logical chunks with
conventional messages.

Fix pass for WP2.1b (fork exit, OpenSpec change `exit-orleans-fork`). Read the change and
the validator report at `openspec/changes/exit-orleans-fork/reviews/validation-1.md`.
For each finding, in order of severity: independently verify it before changing
anything; reproduce the failure or, if you cannot, mark it disputed in the review file
with your reasoning and move on. Fix confirmed findings; leave out-of-scope findings
untouched but record them. Update the review file in place with the disposition of
every finding: fixed / rejected (why) / deferred (where tracked). Re-run the full
`test/Rpc/` suite against stock packages as the final gate. Commit in logical chunks.
Then prepend a `Fix commits: <first-short-sha>..<last-short-sha>` line (the actual
short SHAs of the commits you just made) to the top of the review file, so the next
stage can find them without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** All 11 findings independently re-verified (F1/F2/F9 reproduced with a live repro, none disputed) and dispositioned in `validation-1.md` (fix commits `6fa13e4b2..694e30331`): F1 fixed per the addendum — keyed ("rpc") `GrainReferenceActivator` binds every resolvable interface, no name heuristics, coexistence = keyed-DI boundary (kills F4's hijack vectors too); F2 = explicit unsupported-with-clear-error codec (choice recorded for WP1.8 in design D-13); F3 = stock packs get `-stock` suffix; F5/F6/F7/F8 fixed; F9/F10/F11 recorded; 6 regression tests added (incl. a deliberately non-"Rpc"-named grain); stock gate 132 passed / 2 known-flaky / 1 skipped of 135 + Security 12/12, fork flavor compiles.

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, extended thinking) — only if Stage 3 ran

Report path: `openspec/changes/exit-orleans-fork/reviews/validation-2.md`

--
Fresh review. Read `openspec/changes/exit-orleans-fork/reviews/validation-1.md` (now
annotated with dispositions) and the fix commits (identify them via the
`Fix commits: <first>..<last>` line at the top of that file; if missing, the most
recent commits since the prior review). For each original finding, verify the claimed
disposition: fixed items build/test green now; rejected items' reasoning holds;
deferred items are actually tracked. Re-run the Roslyn internal-access sweep and the
full `test/Rpc/` suite against stock `Microsoft.Orleans.*` packages once more as a
final gate. Also probe fresh: anything the round-1 review under-covered (server-side
`Orleans.Runtime` surface, sample smoke paths). Report anything that doesn't hold up;
if all dispositions verify and the suite is green against stock packages, say so
plainly. Save your full findings verbatim to
`openspec/changes/exit-orleans-fork/reviews/validation-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** All 11 validation-1 dispositions verify and both final gates are green (`validation-2.md`): Roslyn internal-access sweep 0 errors on all 7 `src/Rpc` projects against stock `Microsoft.Orleans.* 9.1.2` with the positive control still firing and `[UnsafeAccessor]` still confined to `OrleansInternals.cs`; `Granville.Rpc.Tests` **134 passed / 0 failed / 1 skipped of 135** (both known-flaky reconnection tests passed this run) + Security **12/12**. F1's fix verified stronger than claimed — **zero** unkeyed `IGrainFactory`/`GrainReferenceActivator`/`IGrainReferenceRuntime` resolutions anywhere in `src/Rpc`, so the keyed-DI boundary is structural; F3 verified further than the fix pass (packed `Orleans.Rpc.Client`, not just the leaf — the `-stock` suffix does propagate to sibling deps). **One new MEDIUM (G1) + 3 LOW doc findings:** round 1 and the fix pass both reasoned about package flavors from a *stale pre-fork-exit artifact* instead of a fresh pack, so D-14 / `Directory.Build.props` / the F3 disposition all wrongly claim the flavors differ in TFM — in fact **both** flavors are now net10.0-only, and `build-all-granville.ps1 -BumpRevision` (the CLAUDE.md-documented build) deletes the feed's stale net8.0 packages, repins the sample, then fails to restore the **net9.0** Shooter with NU1202 (proven). Stage 5 needed.

---

## Stage 5 — Fix pass, round 2 (Fable 5, high effort) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/FORK-EXIT-SPIKE.md`, and `CLAUDE.md` first.
Constraints: keyed DI ("rpc"); net10.0-only; conventional commits.

Fix pass for WP2.1b, round 2 — the last automated round before this goes to a human spec
conversation, so be thorough. Read
`openspec/changes/exit-orleans-fork/reviews/validation-2.md` and the disposition
history in `validation-1.md`. For each round-2 finding: independently verify before
changing anything; fix confirmed findings; mark disputed with reasoning otherwise.
Update `validation-2.md` in place with dispositions. Re-run the full `test/Rpc/` suite
against stock packages. Commit in logical chunks. Then prepend a
`Fix commits: <first-short-sha>..<last-short-sha>` line to the top of the review file.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** All four round-2 findings independently confirmed (none disputed) and closed, dispositions in `validation-2.md` (fix commits `0f4bf7637..b1a23ed4b`): G1 = executable guard `granville/scripts/check-sample-tfm.ps1` fail-fasts `build-granville-rpc-packages.ps1` (before feed deletion) and `build-all-granville.ps1` (before the bump mutates anything) while a Granville.Rpc-consuming sample targets below net10.0 — option (b), preserving WP3.3's sequencing, `-SkipSampleTfmCheck` to override, verified `-BumpRevision` now changes nothing; G2 = D-14 + `Directory.Build.props` comment + validation-1 F3 row corrected (both flavors are net10.0-only, differing only in Orleans dep closure); G3 = WP1.2 → WP1.8/ROADMAP P.1; G4 = obligations pushed into the WP3.3/WP1.8/WP4.1 prompt bodies + tasks.md §9; Part-4 throw-site comment adopted. Final gate green: stock suite 134 passed / 0 failed / 1 skipped of 135 + Security 12/12; `openspec validate --strict` passes. No undisputed findings remain open — WP2.1b is ready for the human spec conversation.

## Stage 6 — Final verification (Opus 4.8, extended thinking) — only if Stage 5 ran

--
Fresh final verification of WP2.1b. Read `openspec/changes/exit-orleans-fork/reviews/validation-2.md`
and the Stage 5 `Fix commits:` range. Verify every disposition against tests/evidence, rerun the
stock RPC and Security gates plus the sample-TFM fail-fast check, and inspect only the final-fix
diff for regressions. Do not fix anything. Record the result in `validation-2.md`; if clean, state
that WP2.1b is validated and ready for the human closure/archive decision. If anything fails, stop
the automated loop and request a human spec decision.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--

**Status: done.** WP2.1b final verification passed: all Stage 5 dispositions hold, stock RPC is 134/0/1 and Security is 12/12, the sample-TFM guard fails safely before mutation, and it is ready for human closure/archive decision.

**If final verification fails: stop. Bring `validation-2.md` to a human
conversation. Regardless of outcome, WP3.3 (machinery deletion) and WP2.2-2.3 (10.2.x bump) must not
start until WP2.1b is closed.**

---
---

# WP2.2-2.3 · Orleans 10.2.x dependency bump (post-fork-exit)
<!-- workflow: priority=40; depends=WP2.1b; closure=closed -->

`change-id: upgrade-orleans-10 (existing)` · `after WP2.1b` · D12 · rewritten 2026-07-11 (was a fork merge; WP2.1b makes it a dependency upgrade)

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Prereq: WP2.1b (fork exit) is closed — `src/Rpc/` builds and tests green against stock
`Microsoft.Orleans.*` 9.1.2 packages. Execute the Orleans 10 upgrade as a **dependency
bump, NOT a fork merge**. An OpenSpec change `upgrade-orleans-10` already exists under
`openspec/changes/` but predates the fork exit — reconcile it first: rewrite its tasks
from "merge the upstream tag" to "bump the package pin" (do not add an upstream remote
or merge anything). On a branch (`orleans-10-upgrade`): bump the `Microsoft.Orleans.*`
references in `src/Rpc/` and `test/Rpc/` from 9.1.2 to the latest stable 10.2.x; fix
breaks — the expected break zone is Orleans 10's serialization changes (ArcBuffer,
codec API changes), which RPC must absorb regardless of the fork exit; if a
serialization issue resists two solid attempts, stop and write up the failure precisely
instead of hacking around it. Re-verify the `OrleansInternals` accessor bindings
against the pinned 10.2.x via the probe canary in `granville/test/fork-exit-spike/`
(the spike verified 10.2.1's internal surface matches 9.1.2 — re-check whatever you
pin; accessor bindings break at runtime, not compile time). Update `VersionPrefix` to
10.2.x and reset `GranvilleRevision`; get `test/Rpc/` passing. Finally write
`granville/scripts/sync-upstream.ps1` + a checklist doc capturing the per-release
routine (ROADMAP 2.3): bump pin → run probe canary → run suite → tag. Do NOT merge to
main — leave the branch for review.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Commits `28b2509cc..518c9259d`. Stock Orleans 10.2.1 is pinned at Granville 10.2.1.1; the runtime canary, 194-pass RPC suite, 12-pass Security suite, executable integration harness, and scripted release-sync gates all pass (1 Ruffles test skipped).
---

## Stage 2 — Validate, round 1 (Sonnet 5, fast triage)

Report path: `openspec/changes/upgrade-orleans-10/reviews/validation-1.md`

--
Read the OpenSpec change `openspec/changes/upgrade-orleans-10/`. This is a fast triage
pass, not a deep adversarial review: on branch `orleans-10-upgrade`, build `src/Rpc/`
and run the full `test/Rpc/` suite against the pinned `Microsoft.Orleans.*` 10.2.x
packages; run the probe canary in `granville/test/fork-exit-spike/` against the same
pin (accessor bindings break at runtime, not compile time); spot-check that the
serialization break zone (ArcBuffer/codec) was addressed with real fixes rather than
suppressions or copy-pasted internals; and confirm `sync-upstream.ps1` + the checklist
doc exist and describe what was actually done. Report anything broken or missing ranked
by severity; do not fix anything unless I ask. Save your full findings verbatim
to `openspec/changes/upgrade-orleans-10/reviews/validation-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Scoped stock 10.2.1 gates pass (194 RPC, 12 Security, canary green), but the executable `test/Rpc` integration harness has a runtime `TypeLoadException`; findings are in `openspec/changes/upgrade-orleans-10/reviews/validation-1.md`.
---

## Stage 3 — Fix pass, round 1 (Opus 4.8, 1M context, extended thinking) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP2.2-2.3 (Orleans 10.2.x bump, branch `orleans-10-upgrade`). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP2.2-2.3 entry and the fix loop), the
OpenSpec change `openspec/changes/upgrade-orleans-10/`, and the validator report at
`openspec/changes/upgrade-orleans-10/reviews/validation-1.md`. For each finding, in
order of severity: independently verify it before changing anything; reproduce the
failure (a failing build/test, or a genuine undocumented-modification gap) or, if you
cannot, mark it disputed in the review file with your reasoning and move on. Fix
confirmed findings; leave out-of-scope findings untouched but record them. Update
`openspec/changes/upgrade-orleans-10/reviews/validation-1.md` in place with the
disposition of every finding: fixed / rejected (why) / deferred (where tracked). Commit
in logical chunks on the `orleans-10-upgrade` branch (do not merge to main). Then
prepend a `Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short SHAs
of the commits you just made) to the top of the review file you just edited, so the next
stage can find them without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** H1/M1/L1 fixed in `cb9b99022..cdd862e44`: stock integration harness and expanded sync gates pass; RPC 194/195 (1 Ruffles skip), Security 12/12, canary 14/14, and 119 Orleans assets are exact at 10.2.1.

---

## Stage 4 — Re-validate, round 2 (Sonnet 5, fast triage) — only if Stage 3 ran

Report path: `openspec/changes/upgrade-orleans-10/reviews/validation-2.md`

--
Fresh review. Read `openspec/changes/upgrade-orleans-10/reviews/validation-1.md` (now
annotated with dispositions) and the fix commits (identify them yourself via `git log
--oneline` — look for a `Fix commits: <first-short-sha>..<last-short-sha>` line the fix
session should have prepended to the top of the review file; if that note is missing,
they're the most recent commits made since the prior review) on branch
`orleans-10-upgrade`. For each original finding, verify the claimed disposition: fixed
items build/test green now; rejected items' reasoning holds; deferred items are actually
tracked. Rebuild `src/Rpc/`, rerun the full `test/Rpc/` suite and the probe canary
once more as a final gate. Report anything that doesn't hold up; if all dispositions
verify and the build is clean with tests green, say so plainly and state that the branch is
ready for human review before merge. Save your full findings verbatim to
`openspec/changes/upgrade-orleans-10/reviews/validation-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** All H1/M1/L1 dispositions verify; final canary, src/Rpc build, supported test/Rpc suite, integration harness, and package audit pass, with legacy utilities tracked in WP3.3; ready for human review before merge.

---

## Stage 5 — Fix pass, round 2 (Opus 4.8, 1M context, extended thinking) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP2.2-2.3, round 2, branch `orleans-10-upgrade` — this is the last automated
round before this goes to a human spec conversation, so be thorough. Read
`openspec/changes/upgrade-orleans-10/reviews/validation-2.md` and the disposition
history in `validation-1.md`. For each round-2 finding: independently verify before
changing anything; fix confirmed findings; mark disputed with reasoning otherwise.
Update `validation-2.md` in place with dispositions. Commit in logical chunks (do not
merge to main). Then prepend a `Fix commits: <first-short-sha>..<last-short-sha>` line
(the actual short SHAs of the commits you just made) to the top of the review file you
just edited, so the next stage can find them without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Validation round 2 came back clean; no round-2 fix pass required.

## Stage 6 — Final verification (Sonnet 5, fast triage) — only if Stage 5 ran

--
Fresh final verification of WP2.2-2.3. Read `openspec/changes/upgrade-orleans-10/reviews/validation-2.md`
and its Stage 5 `Fix commits:` range. Verify all dispositions, rerun the probe canary and stock RPC
and Security gates, and inspect the final-fix diff for regressions or renewed fork/internal access.
Do not fix anything. Record the result in `validation-2.md`; a failure requires a human spec
decision, while a clean result is only ready for human branch approval, not authorization to merge.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--

**Status: skipped — not needed.** Stage 5 did not run.
**If final verification fails: stop. Bring `validation-2.md` to a human
conversation (this is a major-version bump — do not merge to main until the human has reviewed the
branch regardless of automated-round outcome).**

---
---

# WP2.4 · DI coexistence cleanup
<!-- workflow: priority=50; depends=WP1.1; closure=pending -->

`after WP1.1` · D7

## Stage 1 — Implement (Opus 4.8, extended thinking)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP2.4 / D7. Today RPC registers services both keyed ("rpc") and unkeyed,
and correctness depends on registration order relative to Orleans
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

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Commits: `0a6322b35..792ab79f0` — keyed-only defaults, explicit standalone APIs, typed accessors, and registration-order coverage are implemented.

---

## Stage 2 — Validate, round 1 (Sonnet 5)

Report path: `granville/docs/reviews/WP2.4-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item D7. Adversarially review commits
(identify them yourself via `git log --oneline` — they're the most recent commits on
this branch touching the relevant paths for this stage). Add at least one test the
implementer didn't write — try a registration order or DI shape not covered by the
shipped tests (e.g. RPC registered twice, Orleans registered after a partial RPC setup,
or standalone mode toggled mid-lifetime). Confirm the startup diagnostic actually fires
on ambiguous registration and confirm it does NOT false-positive on the three documented
supported orders. Build the solution, run the test suite under `test/Rpc/`. Report
findings ranked by severity; do not fix anything unless I ask. Save your full findings
verbatim to `granville/docs/reviews/WP2.4-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** D7 review found no confirmed DI defect; added client/server ambiguity and duplicate-registration coverage, with the full findings in `granville/docs/reviews/WP2.4-1.md`.

---

## Stage 3 — Fix pass, round 1 (Opus 4.8, extended thinking) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP2.4 (DI coexistence cleanup). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP2.4 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP2.4-1.md`. For each finding, in order of
severity: independently verify it before changing anything; reproduce the failure (write
the failing test) or mark it disputed in the review file with your reasoning. Fix
confirmed findings with tests. Update `granville/docs/reviews/WP2.4-1.md` in place with
the disposition of every finding. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Stage 2 confirmed no real D7 issues (only the known-flaky reconnection tests).
---

## Stage 4 — Re-validate, round 2 (Sonnet 5) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP2.4-2.md`

--
Fresh review. Read `granville/docs/reviews/WP2.4-1.md` (now annotated with dispositions)
and the fix commits (identify them yourself via `git log --oneline` — look for a `Fix
commits: <first-short-sha>..<last-short-sha>` line the fix session should have prepended
to the top of the review file; if that note is missing, they're the most recent commits
made since the prior review). For each original finding, verify the claimed disposition
holds, check for regressions, and try one more DI registration-order combination of your
own as if this were a first review. Report anything that doesn't hold up; if all
dispositions verify and no new issues appear, say so plainly. Save your full findings
verbatim to `granville/docs/reviews/WP2.4-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Stage 3 did not run.

---

## Stage 5 — Fix pass, round 2 (Opus 4.8, extended thinking) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP2.4, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough. Read `granville/docs/reviews/WP2.4-2.md` and the
disposition history in `WP2.4-1.md`. For each round-2 finding: independently verify
before changing anything; reproduce with a failing test or mark disputed with reasoning;
fix confirmed findings with tests. Update `granville/docs/reviews/WP2.4-2.md` in place
with dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Stage 4 did not run.

## Stage 6 — Final verification (Sonnet 5) — only if Stage 5 ran

--
Fresh final verification of WP2.4. Read `granville/docs/reviews/WP2.4-2.md` and its Stage 5
`Fix commits:` range. Verify all dispositions and regression tests, rerun the DI registration-order
matrix, and inspect the final-fix diff. Do not fix anything. Record the result in WP2.4-2.md; any
failure stops the automated loop for a human design decision.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--

**Status: skipped — not needed.** Stage 5 did not run.

**If final verification fails: stop. Bring `WP2.4-2.md` to a human
conversation rather than running a third round.**

---
---

# WP3.1-3.2 · HelloRpc + one-command bootstrap
<!-- workflow: priority=60; depends=WP1.9; closure=closed -->

## Stage 1 — Implement (Sonnet 5, medium thinking)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP3.1-3.2. (1) Create `granville/samples/HelloRpc/` — server + client
console apps, under 300 LOC total, demonstrating: a reliable RPC call, an
unreliable-attributed method, an observer callback, and clean shutdown; heavily
commented as the project's front-door sample; wire it into the samples solution. (2)
Create `granville/scripts/bootstrap.ps1`: from a clean clone, build Granville packages,
set up the local feed, build and run HelloRpc — one command, no prior knowledge. (3)
Change sample package pins from exact revisions (e.g. `9.1.2.203`) to tolerant ranges
(`9.1.2.*`) so a fresh local build satisfies them. Acceptance test: simulate a stranger
— in a pristine `git worktree`, run only `bootstrap.ps1` and confirm HelloRpc runs; fix
everything that gets in the way; document any genuinely unavoidable prerequisite (e.g.
Aspire workload) in the README it prints.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Commits `3e4af1f7d..d484524ba`. HelloRpc, tolerant package bootstrap, and clean-clone smoke verification complete.

---

## Stage 2 — Validate, round 1 (Sonnet 5, fresh session, newcomer simulation)

Report path: `granville/docs/reviews/WP3.1-3.2-1.md`

--
Clean worktree of this repo. Follow `granville/README.md` quick start as a newcomer
would — do not read any other Granville docs first, do not assume prior knowledge of
this codebase. Run `granville/scripts/bootstrap.ps1` and attempt to get `HelloRpc`
running. Report every point of friction in the order you hit it: confusing instructions,
missing prerequisites, build failures, anything that wouldn't work on a machine that's
never seen this repo. Then, having gotten it running, review
`granville/samples/HelloRpc/` itself: is it genuinely under 300 LOC, genuinely
instructive, free of debugging cruft? Report findings ranked by severity; do not fix
anything unless I ask. Save your full findings verbatim to
`granville/docs/reviews/WP3.1-3.2-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** HelloRpc bootstrap completed successfully; validation found onboarding/documentation friction and a contradictory proxy-generation warning, with no source fixes made.

---

## Stage 3 — Fix pass, round 1 (Sonnet 5) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP3.1-3.2 (HelloRpc + bootstrap). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP3.1-3.2 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP3.1-3.2-1.md`. For each friction point /
finding, in order of severity: independently verify it (reproduce the same
clean-worktree experience) before changing anything; fix confirmed issues; if something
in the report doesn't reproduce, mark it disputed with your reasoning. Update
`granville/docs/reviews/WP3.1-3.2-1.md` in place with the disposition of every finding.
Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Fixes cover root/sample onboarding, clean-clone feed/cache initialization, the normal stock proxy-provider log, and bootstrap shutdown latency; clean bootstrap and RPC/security gates pass.

---

## Stage 4 — Re-validate, round 2 (Sonnet 5, fresh session, newcomer simulation) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP3.1-3.2-2.md`

--
Clean worktree of this repo, fresh session, newcomer simulation again — do not read
`granville/docs/reviews/WP3.1-3.2-1.md` until *after* you've attempted the bootstrap
yourself, so your first-contact experience is genuine. Run
`granville/scripts/bootstrap.ps1` and get `HelloRpc` running. Then read `WP3.1-3.2-1.md` and
confirm each previously reported friction point is actually gone. Report any remaining
or new friction. If the experience was smooth end-to-end and nothing from round 1
recurred, say so plainly. Save your full findings verbatim to
`granville/docs/reviews/WP3.1-3.2-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Clean bootstrap and HelloRpc succeeded with no round-1 bootstrap regressions; a new manual-feed handoff issue remains, with build warning noise still deferred to WP3.3.

---

## Stage 5 — Fix pass, round 2 (Sonnet 5) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP3.1-3.2, round 2 — this is the last automated round before this goes to a
human conversation, so be thorough. Read `granville/docs/reviews/WP3.1-3.2-2.md` and the
disposition history in `WP3.1-3.2-1.md`. Fix confirmed remaining friction points; update
`granville/docs/reviews/WP3.1-3.2-2.md` in place with dispositions. Commit in logical chunks.
Then prepend a `Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short
SHAs of the commits you just made) to the top of the review file you just edited, so the
next stage can find them without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** The persistent `Artifacts/Release` feed now survives bootstrap for the documented manual HelloRpc fallback; bootstrap and the two-terminal sample run pass, with warning noise deferred to WP3.3.

## Stage 6 — Final verification (Sonnet 5, newcomer simulation) — only if Stage 5 ran

--
Fresh final verification of WP3.1-3.2. Read `granville/docs/reviews/WP3.1-3.2-2.md` and its Stage 5
`Fix commits:` range, then run the clean-worktree bootstrap as a newcomer. Verify every disposition
and inspect the final-fix diff. Do not fix anything. Record the result in WP3.1-3.2-2.md; any surviving
friction stops the automated loop.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--

**Status: done.** Final verification clean (`15a79b34f`): clean-checkout bootstrap works end-to-end and the manual fallback now restores from the retained feed; only the deferred WP3.3 build-warning noise remains.

**If final verification fails: stop. Bring `WP3.1-3.2-2.md` to a human conversation — a
newcomer sample that still confuses a fresh AI session after two fix rounds needs a design
rethink, not another patch.**

---
---

# WP3.3 · Build machinery consolidation
<!-- workflow: priority=70; depends=WP2.1b,WP3.1-3.2; closure=closed -->

`after WP2.1 decision` · D11

## Stage 1 — Implement (Opus 4.8, 1M context, extended thinking)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP3.3 / D11 — scope first: read `granville/docs/FORK-EXIT-SPIKE.md`; if
the fork exit is a go, consolidate only what survives. Reduce `granville/scripts/` (~66
scripts) + `granville/compatibility-tools/` (~40) to ≤6 canonical entry points (build,
pack, shims-if-still-needed, clean, bump-version, sync-upstream), moving the rest to
`historical/`; replace regex-on-nuspec post-processing with MSBuild pack properties
where feasible; build the type-forwarding generator from source in the pipeline (delete
the committed `.exe`); reconcile the `Directory.Build.targets` variants story
(`.original`/`.compatibility`/`.pack`) into documented, selectable configurations rather
than file-swapping. Prove the consolidated pipeline by producing packages and running
WP3.1-3.2's `bootstrap.ps1` from clean.

Fork-exit obligations transferred from WP2.1b (added 2026-07-12 per validation-2 G4; see
`openspec/changes/exit-orleans-fork/design.md` D-14 and `reviews/validation-2.md` G1–G2) —
these are WP3.3 deliverables, not optional notes: (1) bump every project under
`granville/samples/` that consumes `Granville.Rpc.*` packages from net8.0/net9.0 to
**net10.0** — Granville.Rpc assets are net10.0-only since the fork exit, and the published
`9.1.2.204` feed packages the Shooter currently pins are stale pre-fork-exit net8.0
artifacts; (2) bump `GranvilleRevision` and regenerate + repin the feed when repointing the
Shooter (never regenerate at `204`); (3) drop the `-stock` package-version suffix when the
fork flavor is deleted (design D-14); (4) retire the sample-TFM guard
(`granville/scripts/check-sample-tfm.ps1` and its call sites in
`build-granville-rpc-packages.ps1` / `build-all-granville.ps1`) once the TFM bump lands —
until then it fail-fasts any feed regeneration.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Commits `039fd0be6..31851040b`. Consolidated the stock-Orleans pipeline to six commands, archived fork/shim tooling, produced and repinned net10.0 `10.2.1.2` packages, and passed clean bootstrap, dependency-sync, sample, and upstream compile gates.

---

## Stage 2 — Validate, round 1 (Sonnet 5)

Report path: `granville/docs/reviews/WP3.3-1.md`

--
Read `granville/docs/CRITICAL-REVIEW-2026-07.md` item D11 and
`granville/docs/FORK-EXIT-SPIKE.md`. Adversarially review commits (identify them
yourself via `git log --oneline` — they're the most recent commits on this branch
touching the relevant paths for this stage). In a clean worktree, run every one of the
≤6 canonical scripts from scratch and confirm each succeeds; run
`granville/scripts/bootstrap.ps1` end to end. Diff the produced package contents against
what the pre-consolidation scripts produced (check a prior tag/commit if needed) — flag
any missing files, types, or metadata. Confirm nothing under `historical/` is silently
still depended on by a live script (grep for cross-references). Report findings ranked
by severity; do not fix anything unless I ask. Save your full findings verbatim to
`granville/docs/reviews/WP3.3-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Validation found two High findings: fresh sync requires a pre-created local feed and its RPC gate has one awaited-observer failure; bootstrap and package payload/type comparisons otherwise pass.

---

## Stage 3 — Fix pass, round 1 (Opus 4.8, 1M context, extended thinking) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP3.3 (build machinery consolidation). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP3.3 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP3.3-1.md`. For each finding, in order of
severity: independently verify it before changing anything (reproduce the script failure
or package diff); fix confirmed findings; mark disputed with reasoning otherwise. Update
`granville/docs/reviews/WP3.3-1.md` in place with the disposition of every finding.
Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** All five findings were independently verified and closed in `a01847808..1807a00bd`; fresh sync is green (Security 12/12, RPC 194/1, integration harness), direct sample builds tolerate read-only caches, and all seven packages enforce restored metadata plus an embedded README.

---

## Stage 4 — Re-validate, round 2 (Sonnet 5) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP3.3-2.md`

--
Fresh review, clean worktree. Read `granville/docs/reviews/WP3.3-1.md` (now annotated
with dispositions) and the fix commits (identify them yourself via `git log --oneline` —
look for a `Fix commits: <first-short-sha>..<last-short-sha>` line the fix session
should have prepended to the top of the review file; if that note is missing, they're
the most recent commits made since the prior review). Re-run every canonical script and
`bootstrap.ps1` from scratch. Verify each original finding's disposition holds, check
for regressions, and diff package contents once more. Report anything that doesn't hold
up; if everything verifies clean, say so plainly. Save your full findings verbatim to
`granville/docs/reviews/WP3.3-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** All five prior dispositions verify and the full sync/package/bootstrap gates are green, but fresh `build.ps1 -Samples` still fails until the local feed is packed; a new Medium finding is recorded in WP3.3-2.

---

## Stage 5 — Fix pass, round 2 (Opus 4.8, 1M context, extended thinking) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP3.3, round 2 — this is the last automated round before this goes to a
human conversation, so be thorough. Read `granville/docs/reviews/WP3.3-2.md` and the
disposition history in `WP3.3-1.md`. Fix confirmed remaining findings; update
`granville/docs/reviews/WP3.3-2.md` in place with dispositions. Commit in logical chunks.
Then prepend a `Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short
SHAs of the commits you just made) to the top of the review file you just edited, so the
next stage can find them without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Fixed in `31e7bbe3f`: fresh `build.ps1 -Samples` now regenerates and validates all seven RPC packages before both sample builds; RPC 194/1, Security 12/12, the integration harness, and bootstrap pass.

## Stage 6 — Final verification (Sonnet 5) — only if Stage 5 ran

--
Fresh final verification of WP3.3. Read `granville/docs/reviews/WP3.3-2.md` and its Stage 5
`Fix commits:` range. Verify all dispositions, execute every canonical script from a clean worktree,
and inspect the final-fix diff. Do not fix anything. Record the result in WP3.3-2.md; any failure
stops the automated loop.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--

**Status: done.** Final verification green after human follow-up (`eedf9f792`). Both automated rounds failed only inside the Codex sandbox's read-only-NuGet-cache worktree (MSB3101, then CS0006); neither reproduces outside it. Verified by hand from a clean worktree: cold `build.ps1`, `build.ps1 -Samples`, `pack.ps1` (7 packages) and `bootstrap.ps1` all succeed; `sync-upstream.ps1 -VerifyOnly` runs (its detached-HEAD null-ref is fixed to report the branch guard).

**If final verification fails: stop. Bring `WP3.3-2.md` to a human
conversation rather than running a third round.**

---
---

# WP3.4-3.5 · Publish + docs curation
<!-- workflow: priority=80; depends=WP3.3; closure=closed -->

`human-in-the-loop for the actual nuget.org push`

## Stage 1 — Implement (Sonnet 5, medium thinking)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP3.4-3.5. (1) Prepare nuget.org publication of `Granville.Rpc.*`:
package metadata (description, tags, repo URL, license, README embedding), a
`publish.ps1` that pushes with an API key I will supply — stop before actually pushing.
(2) Docs curation: promote `src/Rpc/docs/Differences-from-Orleans.md` to a first-class,
current, user-facing document (verify each claim against the post-Phase-1 code); move
bug-diary/historical docs under `historical/`; refresh `src/Rpc/README.md` (stale
July-2025 benchmark framing, Quick Start code accuracy) and sample READMEs; ensure
`granville/README.md` status section reflects Phase 1–2 outcomes. Alpha honesty: every
user-facing doc states what is and isn't Orleans semantics and current limitations.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Commits `bd35ff76e..587f6c683`. NuGet metadata and non-pushing publication tooling are ready; current alpha docs are curated and stale implementation notes are archived.

---

## Stage 2 — Validate, round 1 (Opus 4.8, fast mode)

Report path: `granville/docs/reviews/WP3.4-3.5-1.md`

--
Fact-check pass over every user-facing doc touched or referenced by commits (identify
them yourself via `git log --oneline` — they're the most recent commits on this branch
touching the relevant paths for this stage) (`granville/README.md`, `src/Rpc/README.md`,
`src/Rpc/docs/Differences-from-Orleans.md`, sample READMEs, package metadata/README
embedding). Every capability claim must be traceable to code or a passing test — for
each claim, either cite the file/test that backs it or list it as unverifiable. Check
specifically for claims that were true before Phase 1 but are now stale (e.g. anything
about dispatch, delivery modes, reconnection, activation semantics that Phase 1
changed). Confirm the alpha-honesty requirement: limitations and Orleans-semantics
differences are stated plainly, not buried. Report findings ranked by severity; do not
fix anything unless I ask. Save your full findings verbatim to
`granville/docs/reviews/WP3.4-3.5-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Fact-check recorded one high-severity stale linked-security-doc finding, one medium coupling-disclosure gap, and otherwise current Phase 1 capability/alpha disclosures.

---

## Stage 3 — Fix pass, round 1 (Sonnet 5) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP3.4-3.5 (publish + docs curation). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP3.4-3.5 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP3.4-3.5-1.md`. For each unverifiable or stale
claim: either find the code/test that backs it and cite it, or correct the doc to match
reality, or mark it disputed with reasoning if you believe the validator missed the
supporting evidence. Update `granville/docs/reviews/WP3.4-3.5-1.md` in place with the
disposition of every finding. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Corrected stale security, Orleans-coupling, and publication-readiness claims; recorded all WP3.4–3.5-1 dispositions.

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, fast mode) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP3.4-3.5-2.md`

--
Fresh fact-check pass. Read `granville/docs/reviews/WP3.4-3.5-1.md` (now annotated with
dispositions) and the fix commits (identify them yourself via `git log --oneline` — look
for a `Fix commits: <first-short-sha>..<last-short-sha>` line the fix session should
have prepended to the top of the review file; if that note is missing, they're the most
recent commits made since the prior review). Re-verify every claim in the touched docs
against code/tests once more, independent of the round-1 list. Report anything still
unverifiable or stale; if everything checks out, say so plainly. Save your full findings
verbatim to `granville/docs/reviews/WP3.4-3.5-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Round 2 verified all three prior dispositions but found a PSK plaintext-enforcement overstatement and stale PSK-guide API/example claims; Stage 5 is required.

---

## Stage 5 — Fix pass, round 2 (Sonnet 5) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP3.4-3.5, round 2 — last automated round. Read
`granville/docs/reviews/WP3.4-3.5-2.md` and the disposition history in `WP3.4-3.5-1.md`. Correct
remaining stale/unverifiable claims; update `granville/docs/reviews/WP3.4-3.5-2.md` in place
with dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Corrected PSK security guarantees, timeout/API documentation, and Shooter example claims; focused security and RPC tests pass.

## Stage 6 — Final verification (Opus 4.8, fast mode) — only if Stage 5 ran

--
Fresh final verification of WP3.4-3.5. Read `granville/docs/reviews/WP3.4-3.5-2.md` and its Stage 5
`Fix commits:` range. Fact-check every disposition and changed claim, inspect package contents, and
confirm no command can publish without explicit human action. Do not fix or publish anything.
Record the result in WP3.4-3.5-2.md; any failure stops the automated loop.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--
**Status: done.** All dispositions and changed claims verified; seven temporary packages inspected and publication remains explicit human action.

**If final verification fails: stop. Bring `WP3.4-3.5-2.md` to a human conversation. Remember:
do not run `publish.ps1` against the real API key until you have explicitly reviewed and approved
it — no automated stage in this package is authorized to actually push to nuget.org.**

---
---

# WP4.1 · Shooter stabilization
<!-- workflow: priority=90; depends=WP3.3,WP1.9; closure=closed -->

## Stage 1 — Implement (Opus 4.8, 1M context, extended thinking; delegate zone-specific debugging to the `shooter-zone-debugger` agent as needed)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

WP4.1. Framework Phase 1 has landed; now stabilize the Shooter. (1) Re-test
each issue in `granville/samples/Rpc/issues/` and `KNOWN-ISSUES.md` against current bits
— close what WP1.4/WP1.3 fixed, with evidence. (2) Decompose
`Shooter.Client.Common/GranvilleRpcGameClientService.cs` (4,285 LOC): delete hand-rolled
reconnect/health logic superseded by the framework (see the WP1.3 proposal's deletability
notes), extract zone-transition UX logic into focused classes, remove `[CHAT_DEBUG]`-era
logging and reflection probes. (3) Chase remaining criticals (client hang 42–45s,
zone-transition deadlock) using `granville/samples/Rpc/docs/` debugging guides; use the
`sh:*` skills to run and analyze. Goal: `run-tests.sh --simple` green + a 15-minute
3-bot soak with zero deadlocks/hangs in logs.

Precondition (added 2026-07-12 per WP2.1b validation-2 G4): WP3.3 must already have bumped
the Shooter to net10.0 and repointed it at stock Orleans + freshly built `Granville.Rpc.*`
packages. If it hasn't, stop and run WP3.3 first — the sample tree still pins stale
pre-fork-exit `9.1.2.204` net8.0 artifacts, and regenerating the feed breaks its restore
(`granville/scripts/check-sample-tfm.ps1` guards this; see exit-orleans-fork
validation-2 G1).

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Commits `208eb158c..4e484071f`. Shooter now delegates recovery to Granville RPC, synchronizes zone/game-phase handoffs, passes all 8 simple tests, and completed a 15-minute 3-bot soak with 46 transitions and zero hangs, deadlocks, timeouts, or evictions.

---

## Stage 2 — Validate, round 1 (Sonnet 5)

Report path: `granville/docs/reviews/WP4.1-1.md`

--
Read `granville/samples/Rpc/issues/` and `KNOWN-ISSUES.md` as they now stand after
commits (identify them yourself via `git log --oneline` — they're the most recent
commits on this branch touching the relevant paths for this stage). Re-run the 15-minute
3-bot soak yourself (fresh instance) and grep logs for the failure signatures previously
listed in each issue file. For every issue marked closed/resolved in this change,
confirm the evidence is real and reproducible, not just asserted. Confirm `run-tests.sh
--simple` is actually green. Spot-check that `GranvilleRpcGameClientService.cs`'s
decomposition didn't silently drop functionality (compare behavior, not just line
count). Report findings ranked by severity, including any issue that was marked closed
but isn't; do not fix anything unless I ask. Save your full findings verbatim to
`granville/docs/reviews/WP4.1-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Fresh soak and simple tests passed, but browser/TLS closure evidence and the published soak-count baseline were not fully reproducible, and page watchdogs remain.

---

## Stage 3 — Fix pass, round 1 (Opus 4.8, 1M context, extended thinking) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP4.1 (Shooter stabilization). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP4.1 entry and the fix loop) and the
validator report at `granville/docs/reviews/WP4.1-1.md`. For each finding, in order of
severity: independently verify it (re-run the soak, re-check the issue) before changing
anything; fix confirmed findings; mark disputed with reasoning otherwise, and be honest
if an issue you thought was closed isn't. Update `granville/docs/reviews/WP4.1-1.md` in
place with the disposition of every finding. Commit in logical chunks. Then prepend a
`Fix commits: <first-short-sha>..<last-short-sha>` line (the actual short SHAs of the
commits you just made) to the top of the review file you just edited, so the next stage
can find them without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Fix commits `cf663d35b..aa034b7db`; competing recovery watchdogs removed, stabilization gates made reproducible, 9 simple tests and the 44-transition fix-pass soak passed, and browser/TLS isolation was independently reproduced.

---

## Stage 4 — Re-validate, round 2 (Sonnet 5) — only if Stage 3 ran

Report path: `granville/docs/reviews/WP4.1-2.md`

--
Fresh review. Read `granville/docs/reviews/WP4.1-1.md` (now annotated with dispositions)
and the fix commits (identify them yourself via `git log --oneline` — look for a `Fix
commits: <first-short-sha>..<last-short-sha>` line the fix session should have prepended
to the top of the review file; if that note is missing, they're the most recent commits
made since the prior review). Re-run the 15-minute 3-bot soak once more and
`run-tests.sh --simple`. Verify each original finding's disposition holds. Report
anything that doesn't hold up; if everything verifies clean, say so plainly. Save your
full findings verbatim to `granville/docs/reviews/WP4.1-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** All four WP4.1-1 dispositions verify cleanly; the fresh soak passed 180/180, 180/180, and 179/179 healthy samples with 35 transitions and zero failure signatures, and `run-tests.sh --simple` passed 9/9.

---

## Stage 5 — Fix pass, round 2 (Opus 4.8, 1M context, extended thinking) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP4.1, round 2 — last automated round. Read
`granville/docs/reviews/WP4.1-2.md` and the disposition history in `WP4.1-1.md`. Fix
confirmed remaining findings; update `granville/docs/reviews/WP4.1-2.md` in place with
dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Round-2 re-validation came back clean; no round-2 fix pass required.

## Stage 6 — Final verification (Sonnet 5) — only if Stage 5 ran

--
Fresh final verification of WP4.1. Read `granville/docs/reviews/WP4.1-2.md` and its Stage 5
`Fix commits:` range. Verify every disposition, rerun the simple test and soak gates, inspect logs
for the recorded signatures, and review the final-fix diff. Do not fix anything. Record the result
in WP4.1-2.md; any failure stops the automated loop.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--

**Status: skipped — not needed.** Stage 5 did not run.

**If final verification fails (especially a still-open critical): stop.
Bring `WP4.1-2.md` to a human conversation rather than running a third round.**

---
---

# WP5.1 · PSK security fix
<!-- workflow: priority=90; depends=WP2.2-2.3; closure=closed -->

`change-id: enforce-psk-encryption` · D9

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP5.1 / D9. In `src/Rpc/Orleans.Rpc.Security/`
(`PskEncryptedTransport`): when PSK is configured, reject unauthenticated/non-handshake
traffic outright — the current pass-through-unencrypted fallback is a downgrade
vulnerability; pass-through becomes an explicit `AllowUnencrypted` opt-in flagged as
insecure in docs. Add server authentication to the handshake (mutual proof, not just
client-proves-to-server); review the single `_clientHandshakeCompletion` field for
multi-connection correctness; check nonce/replay handling in the AES-GCM usage. OpenSpec
proposal first (`change-id: enforce-psk-encryption`) since this changes security
behavior. Tests: unauthenticated client is rejected; downgrade attempt fails; wrong-PSK
fails cleanly; replayed handshake fails.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Commits `16232b85a..884f06073`. Encrypted-only PSK v2 now mutually authenticates each connection, uses allocation-free 25-byte-overhead records with replay-safe UDP reordering, and passes the security/RPC gates.

---

## Stage 2 — Validate, round 1 (Fable 5, high effort — adversarial security review)

Report path: `openspec/changes/enforce-psk-encryption/reviews/validation-1.md`

--
Adversarially attack the PSK transport in `src/Rpc/Orleans.Rpc.Security/` at commits
(identify them yourself via `git log --oneline` — they're the most recent commits on
this branch touching the relevant paths for this stage): attempt downgrade, replay,
reflection, wrong-key, and connection-confusion attacks in test form. Read
`granville/docs/CRITICAL-REVIEW-2026-07.md` item D9 and the OpenSpec change
`openspec/changes/enforce-psk-encryption/` first for the intended threat model. Also run
the repo's `/security-review` skill over the diff. Your job is to break this, not admire
it: try every angle — multi-connection races on handshake state, nonce reuse, timing
side-channels in the comparison logic, and whether `AllowUnencrypted` can be tricked on
when it shouldn't be. Build the solution, run the test suite under `test/Rpc/`, and
write at least two new attack-simulation tests. Report findings ranked by severity; do
not fix anything unless I ask. Save your full findings verbatim to
`openspec/changes/enforce-psk-encryption/reviews/validation-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Adversarial security audit (`reviews/validation-1.md`, `2f71c07fb`) found no exploitable confidentiality/integrity/authentication defect across all seven risk areas; only non-blocking hardening notes H1 (handshake-abort, DoS-class), H2 (documented AllowUnencrypted), H3 (dead config surface).

---

## Stage 3 — Fix pass, round 1 (Fable 5, high effort) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP5.1 (`enforce-psk-encryption`). Security findings get zero benefit of the
doubt: read `granville/docs/AI-PROMPTING-PLAN-2026-07.md` (WP5.1 entry and the fix loop),
the OpenSpec change `openspec/changes/enforce-psk-encryption/`, and the validator report
at `openspec/changes/enforce-psk-encryption/reviews/validation-1.md`. For each finding,
in order of severity: independently verify it (reproduce the attack) before changing
anything; if you believe a finding is not exploitable, you must demonstrate why with a
test proving the attack fails against current code, not just assert it. Fix confirmed
findings with tests. Update
`openspec/changes/enforce-psk-encryption/reviews/validation-1.md` in place with the
disposition of every finding. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Round-1 security validation found no exploitable defect (only DoS-class/hardening notes).

---

## Stage 4 — Re-validate, round 2 (Fable 5, high effort — adversarial security review) — only if Stage 3 ran

Report path: `openspec/changes/enforce-psk-encryption/reviews/validation-2.md`

--
Fresh adversarial security review. Read
`openspec/changes/enforce-psk-encryption/reviews/validation-1.md` (now annotated with
dispositions) and the fix commits (identify them yourself via `git log --oneline` — look
for a `Fix commits: <first-short-sha>..<last-short-sha>` line the fix session should
have prepended to the top of the review file; if that note is missing, they're the most
recent commits made since the prior review). For each original finding, verify the
claimed disposition: fixed items have a test proving the attack now fails and that it
succeeded pre-fix; rejected items' proof-of-non-exploitability holds up to your own
scrutiny. Then run a full fresh attack pass of your own against the PSK transport,
independent of the round-1 list, plus the `/security-review` skill again. Report
anything that doesn't hold up; if all dispositions verify and no new attack surface
appears, say so plainly. Save your full findings verbatim to
`openspec/changes/enforce-psk-encryption/reviews/validation-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Stage 3 did not run.

---

## Stage 5 — Fix pass, round 2 (Fable 5, high effort) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP5.1, round 2 — this is the last automated round before this goes to a
human conversation. Given this is security-critical, treat any surviving disputed
finding as fixed unless you can prove otherwise with a test. Read
`openspec/changes/enforce-psk-encryption/reviews/validation-2.md` and the disposition
history in `validation-1.md`. Fix confirmed remaining findings; update `validation-2.md`
in place with dispositions. Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: skipped — not needed.** Stage 4 did not run.

## Stage 6 — Final verification (Fable 5, high effort) — only if Stage 5 ran

--
Fresh adversarial final verification of WP5.1. Read
`openspec/changes/enforce-psk-encryption/reviews/validation-2.md` and the Stage 5 `Fix commits:`
range. Re-run every attack regression and verify every disposition, then inspect the final-fix diff
for new downgrade, replay, nonce, timing, or connection-confusion risks. Do not fix anything.
Record the result in validation-2.md; any failure stops the automated loop and blocks WP5.2.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--

**Status: skipped — not needed.** Stage 5 did not run.

**If final verification fails: stop — do not consider this package's
security posture acceptable until a human has reviewed `validation-2.md` directly. Do not proceed
to WP5.2 (the upstream pitch) while this is open.**

---
---

# WP5.2 · upstream pitch
<!-- workflow: priority=100; depends=WP3.4-3.5,WP4.1,WP5.1; closure=closed -->

`you co-edit before posting — nothing here authorizes actually posting`

## Stage 1 — Draft (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first.

Draft the dotnet/orleans pitch (WP5.2, critical-review D10 path 2). Read
`granville/docs/FORK-EXIT-SPIKE.md` and the fork-machinery internal-API inventory
(assessment §3 / critical review D10). Produce
`granville/docs/upstream-pitch/DRAFT-ISSUE.md`: a GitHub discussion/issue proposing a
supported extensibility surface for alternate transports/dispatchers — transport-neutral
framing, concrete API list with per-API justification, published Granville.Rpc as the
motivating case, offer to contribute and maintain. Tone: humble, concrete, zero
entitlement; acknowledge maintainer support-cost concerns and propose the smallest
viable surface (if the UnsafeAccessor spike succeeded, frame as "bless/stabilize this
surface"). Include a short appendix mapping each requested API to what breaks without
it. I will edit before posting — do not post anything.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Commits `6d774e6ac..6d774e6ac`. Drafted the transport-neutral Orleans SPI pitch around the existing invocation/reference surface plus two narrow gaps—generated-proxy activation and scoped grain-context entry—with bounded-support commitments and a breakage appendix.

---

## Stage 2 — Red-team read (Opus 4.8, extended thinking)

Report path: `granville/docs/upstream-pitch/red-team-1.md`

--
You are a skeptical dotnet/orleans maintainer encountering
`granville/docs/upstream-pitch/DRAFT-ISSUE.md` for the first time. What's your first
objection? Your second? Where does the draft fail to preempt them — vague API
justifications, missing maintenance-burden answer, unclear scope creep risk,
insufficient evidence the requester will actually maintain this? Also check factual
grounding: does every claim in the draft trace back to
`granville/docs/FORK-EXIT-SPIKE.md` or the critical review, or does it overreach? Be
genuinely hard to convince — this is the audience the real draft has to survive. Save
your full findings verbatim to `granville/docs/upstream-pitch/red-team-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Red-team review found the pitch not ready: its API/support boundary is underspecified, the ambient-context and proxy asks need separate evidence, and several factual claims lack the requested source trail.

---

## Stage 3 — Revise (Fable 5, high effort) — only if Stage 2 found real objections

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first.

Revise `granville/docs/upstream-pitch/DRAFT-ISSUE.md` against the red-team read at
`granville/docs/upstream-pitch/red-team-1.md`. For each objection: address it directly
in the draft (strengthen the justification, add the missing answer, narrow the scope)
or, if you believe the objection is off-base for this audience, leave a note in
`red-team-1.md` explaining why and leave the draft as-is on that point — do not silently
ignore an objection. Update `red-team-1.md` in place with a disposition per objection.
Do not post anything.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Narrowed the pitch to one construction-only activation helper, made its evidence and support boundaries explicit, and recorded dispositions for every round-one objection.

---

## Stage 4 — Second red-team read (Opus 4.8, extended thinking) — only if Stage 3 ran

Report path: `granville/docs/upstream-pitch/red-team-2.md`

--
Fresh skeptical-maintainer read of the revised
`granville/docs/upstream-pitch/DRAFT-ISSUE.md`. Read
`granville/docs/upstream-pitch/red-team-1.md` (now annotated with dispositions) first,
then react to the current draft as if seeing it for the first time. Are the round-1
objections genuinely addressed, or just reworded around? Raise any new objections a
first-time reader would have. Save your full findings verbatim to
`granville/docs/upstream-pitch/red-team-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** The revised pitch genuinely removes the broad SPI/proxy asks, but its public activator wrapper still grants an arbitrary ambient-context callback and lacks the required real-consumer/public evidence.

---

## Stage 5 — Final revise (Fable 5, high effort) — only if Stage 4 found real objections

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first.

Final revision pass — this is the last automated round. Read
`granville/docs/upstream-pitch/red-team-2.md` and the disposition history in
`red-team-1.md`. Address remaining objections in `DRAFT-ISSUE.md` or record why you're
leaving them, updating `red-team-2.md` in place. Do not post anything.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Recast the ask as a default-activator-only design question, made its unavoidable ambient authority explicit, fixed the async contract, and retained real-consumer/public-evidence gates as human blockers.

## Stage 6 — Final verification (Opus 4.8, extended thinking) — only if Stage 5 ran

--
Fresh final skeptical-maintainer verification of WP5.2. Read
`granville/docs/upstream-pitch/red-team-2.md`, its Stage 5 dispositions, and the final revised
`DRAFT-ISSUE.md`. Verify each disposition and review the final revision as a first-time Orleans
maintainer. Do not revise or post anything. Record the result in red-team-2.md; any unresolved
material objection returns the draft to the human rather than triggering a third revision pass.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.
--

**Status: done.** Final review returns the still-unpostable pitch to the human: its admitted ambient-authority policy decision and all real-consumer/public-evidence gates remain unresolved; no third revision was started.

**After this: the draft is yours. Read it yourself regardless of how clean the red-team rounds
came back — you are the one whose name and credibility go on the actual GitHub post, and only you
can decide it's ready.**

---
---

# WP1.8 · `IAsyncEnumerable` streaming — rework and wire up
<!-- workflow: priority=10; depends=WP1.1,WP1.3,WP1.5; closure=closed -->

`change-id: rework-async-enumerable-streaming` · `after WP1.1, WP1.3, WP1.5` · added 2026-07-10

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.8: make `IAsyncEnumerable<T>` grain methods actually work end to end
over Granville RPC. Today the path is dead code: the client entry point
(`RpcGrainReference.InvokeAsyncEnumerableMethodAsync`) has no callers, and the server
half (`RpcConnection.HandleAsyncEnumerableRequestAsync` in
`src/Rpc/Orleans.Rpc.Server/`) still resolves the target method by the legacy
alphabetical method ordinal that WP1.1 eliminated for regular calls. OpenSpec proposal
first (`change-id: rework-async-enumerable-streaming`) covering: method identity carried
by the serialized invokable (or equivalent post-WP1.1 mechanism), never an ordinal;
wiring the client call path so an `IAsyncEnumerable<T>`-returning interface method
transparently streams (identify where `RpcGrainReferenceRuntime`/generated proxies must
branch); deletion of the legacy `0x00` framing and any now-dead scaffolding; end-to-end
cancellation semantics (consumer dispose / `WithCancellation` propagates a stop to the
server and tears down server-side enumeration — no leaked enumerators); backpressure or
an explicitly documented lack of it; interaction with WP1.5 activation semantics (does an
active stream count as activity for idle eviction? do stream items respect serial
turns?); and the reconnect story — streams fault with `RpcConnectionLostException` per
the published `rpc-client-resilience` spec (MODIFY that spec's async-enumerable
requirement if behavior changes, and note its "unreachable code" caveat is being
removed). Update `src/Rpc/docs/` docs that call the path unimplemented. Gate, implement,
test. Tests must cover: a real grain method streaming N items to a client; concurrent
streams from one client; cancellation mid-stream verified on the server side (enumerator
disposed); server kill mid-stream faulting the consumer promptly; and eviction/stream
interplay. Verify with the suite in `test/Rpc/`.

Fork-exit constraint (added 2026-07-11 — see `granville/docs/FORK-EXIT-SPIKE.md`):
prefer public Orleans APIs throughout and do NOT add any new Orleans-internal-API
dependencies. The internal `Orleans.Runtime.Utilities.AsyncEnumerable<T>` and
`InterfaceToImplementationMappingCache` usages this rework touches are slated for
elimination in WP2.1b — replace them with public or own types (e.g.
`System.Threading.Channels`), not new internal access.

Cancellation constraint (added 2026-07-12 per WP2.1b validation-2 G4 — see
`openspec/changes/exit-orleans-fork/design.md` D-13 and ROADMAP P.1):
`GrainCancellationToken` is explicitly unsupported over RPC since the fork exit — both
hosts register a `NotSupportedException` codec, and bridging the internal runtime could
only ever restore serialization, never propagation. Do not reintroduce it. Design this
change's stream-cancel control message (`RpcAsyncEnumerableCancel`) so the future
plain-`CancellationToken` unary cancellation (ROADMAP P.1) can share its shape — a cancel
message correlated to the in-flight request id.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Commits `c8a0555ee`..`1c8dbbb65`. 2026-07-12 — streams now ride Orleans' own pull-based enumeration over the existing unary invokable dispatch (generated `AsyncEnumerableRequest<T>` = the serialized method identity; new public-API `RpcAsyncEnumerableGrainExtension` server-side, batching/heartbeats/orphan-expiry/deactivation-teardown, stream starts authorized against the streamed method); the entire push protocol was deleted (wire bytes 6–8 reserved, `0x00` framing, `RpcAsyncEnumerableManager`, `RpcInterfaceMethodMap`, and the `VoidTaskResultCodec` `IFieldCodec<object>` net that silently nulled every polymorphic `object` field) — note for Stage 2: `RpcAsyncEnumerableCancel` is gone by design (pull model tears down via unary `DisposeAsync`; P.1 designs its cancel message fresh — design.md D-3); gates: `StreamingTests` 11/11 both flavors, stock suite 143/2-known-flaky/1-skip of 146, Security 12/12, fork flavor compiles, `openspec validate --strict` passes.

---

## Stage 2 — Validate, round 1 (Opus 4.8, extended thinking)

Report path: `openspec/changes/rework-async-enumerable-streaming/reviews/validation-1.md`

--
Read WP1.8 in `granville/ROADMAP.md` and the OpenSpec change
`openspec/changes/rework-async-enumerable-streaming/`. Adversarially review commits
`c8a0555ee..1c8dbbb65` against that spec. Do not widen or infer the range from recent
history; other work packages overlap these paths. Your job is
to find what's wrong, not to summarize what's right: hunt for correctness bugs, race
conditions, leaked server-side enumerators, behavior the spec promises but the code
doesn't deliver, and missing test coverage. Stress the lifecycle edges specifically:
cancel racing item delivery, consumer abandoning the enumerable without disposing, a
stream outliving its activation's idle-eviction window, a slow consumer versus a fast
producer (unbounded buffering?), overloaded streaming methods, and a mid-stream server
kill racing reconnection. Build the solution, run the test suite under `test/Rpc/`, and
write at least two new tests that attempt to break the change. Report findings ranked by
severity; do not fix anything unless I ask. Save your full findings verbatim to
`openspec/changes/rework-async-enumerable-streaming/reviews/validation-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Validation-1 (`reviews/validation-1.md`) found 1 confirmed Medium/High defect — F1: `MoveNext`/`DisposeAsync` polls are re-authorized against `IAsyncEnumerableGrainExtension` (not implicitly authorized by the start as D-8 claims), so a default-deny/whitelist filter faults authorized streams mid-enumeration and leaks server-side enumerators via denied teardown — plus F2 (parked-long-poll deactivation latency + spurious warning, confirmed), F3/F4 (misconfig sweep + MoveNext-mismatch leak, plausible), and 2 test gaps now closed (overload resolution, slow-consumer buffering; suite 145/2/1 with the 2 known reconnection flakes). Nothing fixed per instructions.

---

## Stage 3 — Fix pass, round 1 (Fable 5, high effort) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.8 (`rework-async-enumerable-streaming`). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (fix loop), the OpenSpec change
`openspec/changes/rework-async-enumerable-streaming/`, and the validator report at
`openspec/changes/rework-async-enumerable-streaming/reviews/validation-1.md`. For each
finding, in order of severity: independently verify it before changing anything — the
validator can be wrong; reproduce the failure (write the failing test) or, if you
cannot, mark it disputed in the review file with your reasoning and move on. Fix
confirmed findings with tests; leave out-of-scope findings untouched but record them.
Update the review file in place with the disposition of every finding: fixed / rejected
(why) / deferred (where tracked). Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Fix commit `c29b8550e` closes F1–F4 with independently failing regressions (default-deny continuation authorization, prompt parked-poll deactivation, active-poll expiry safety, and type-mismatch teardown); F5/F6 coverage remains green, StreamingTests are 17/17, Security is 12/12, and the RPC gate is 149/0/1 after excluding only the two documented reconnection flakes.

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, extended thinking) — only if Stage 3 ran

Report path: `openspec/changes/rework-async-enumerable-streaming/reviews/validation-2.md`

--
Fresh review. Read
`openspec/changes/rework-async-enumerable-streaming/reviews/validation-1.md` (now
annotated with dispositions) and the fix commits (identify them yourself via `git log
--oneline` — look for a `Fix commits: <first-short-sha>..<last-short-sha>` line the fix
session should have prepended to the top of the review file; if that note is missing,
they're the most recent commits made since the prior review). For each original finding,
verify the claimed disposition: fixed items have a test and the test fails on the
pre-fix commit; rejected items' reasoning holds; deferred items are actually tracked.
Then check the fixes themselves for regressions, and do one more adversarial pass of
your own over the streaming lifecycle edges as if this were a first review. Report
anything that doesn't hold up; if all dispositions verify and no new issues appear, say
so plainly. Save your full findings verbatim to
`openspec/changes/rework-async-enumerable-streaming/reviews/validation-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** All Validation-1 dispositions verify, but validation-2 confirmed one new Medium/High orphan-sweep lifecycle defect (an untracked non-cooperative iterator can outlive its activation); Stage 5 is required.

---

## Stage 5 — Fix pass, round 2 (Fable 5, high effort) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.8, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough. Read
`openspec/changes/rework-async-enumerable-streaming/reviews/validation-2.md` and the
disposition history in `validation-1.md`. For each round-2 finding: independently verify
before changing anything; reproduce with a failing test or mark disputed with reasoning;
fix confirmed findings with tests. Update `validation-2.md` in place with dispositions.
Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** N1 confirmed and fixed in `e2d630064`; orphan cleanup now blocks deactivation and successor activation until legal iterator teardown completes, with both 18/18 streaming flavors and the 152/1-skipped RPC gate green.

## Stage 6 — Final verification (Opus 4.8, extended thinking) — only if Stage 5 ran

--
Fresh final verification of WP1.8. Read
`openspec/changes/rework-async-enumerable-streaming/reviews/validation-2.md` and the Stage 5
`Fix commits:` range. Verify every disposition and regression test, rerun StreamingTests plus the
RPC and Security gates, and inspect the final-fix diff for lifecycle regressions. Do not fix
anything. Record the result in validation-2.md; if clean, state that WP1.8 is validated and ready
for its human closure/archive decision. A failure stops the automated loop.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--
**Status: done.** WP1.8 final verification passed: all dispositions hold, both 18/18 StreamingTests flavors plus the 152/1-skipped stock RPC and 12/12 Security gates are green, and it is ready for human closure/archive review.

**If final verification fails: stop. Bring `validation-2.md` to a human
conversation rather than running a third round.**

---
---

# WP1.9 · Observer support (`IGrainObserver`) over RPC
<!-- workflow: priority=30; depends=WP1.8,WP1.3; closure=closed -->

`change-id: add-observer-support` · `after WP1.8 and WP1.3 close` · added 2026-07-10

## Stage 1 — Implement (Fable 5, high effort)

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Implement WP1.9: `IGrainObserver` support over Granville RPC. Today
`RpcClusterClient.CreateObjectReference<T>` throws `NotSupportedException` and
`OutsideRpcClient.OnDataReceived` has no path for server-initiated requests — the
transport is already duplex UDP, so no new connection is needed. OpenSpec proposal first
(`change-id: add-observer-support`) covering: a client-side object directory backing
`CreateObjectReference`/`DeleteObjectReference` (follow Orleans' semantics and
addressing shape as the reference, per CLAUDE.md); the server→client invocation path —
serialized invokable dispatched over the existing connection, reusing WP1.1's dispatch
machinery, with a per-connection observer registry on the server that is torn down when
the connection dies; delivery semantics for observer callbacks (fire-and-forget vs
awaited, ordering, and what happens when the client is slow or gone); interaction with
WP1.5 activation semantics on the server side (does invoking an observer from inside a
grain turn block the turn?); authorization/validation of server-initiated calls on the
client (only registered object ids are invokable — reject anything else loudly); and the
reconnection interplay: because the framework now tracks observer registrations, MODIFY
the published `openspec/specs/rpc-client-resilience/spec.md` re-registration requirement
— decide and specify whether registrations are automatically re-established after the
`Connected(IsReconnection)` handshake or remain the application's job, and document the
choice in `src/Rpc/docs/CONNECTION-RESILIENCE.md`. Acceptance case from the Shooter
sample: its `GameObserver`-style push updates should be expressible with plain
`IGrainObserver` (note in the proposal what Shooter code becomes deletable; actual
Shooter migration can be deferred to Phase 4). Gate, implement, test. Tests must cover:
subscribe → server-pushed callbacks received; unsubscribe stops delivery; two clients
observing one grain receive independent callbacks; a dead/disconnected client's
registration is cleaned up server-side and does not stall the grain; an unknown object
id from the server is rejected; and the specified reconnect behavior (automatic
re-registration or documented hook) has a test proving it. Verify with the suite in
`test/Rpc/`.

Fork-exit constraint (added 2026-07-11 — see `granville/docs/FORK-EXIT-SPIKE.md`):
prefer public Orleans APIs throughout and do NOT add any new Orleans-internal-API
dependencies — WP2.1b will move `src/Rpc/` onto stock `Microsoft.Orleans.*` packages,
where internals are unreachable except via the small `OrleansInternals` shim.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Commits `e4bb29936..7610223bd`. Protocol-v3 observer references, bounded validated callback dispatch, disconnect/reconnect routing, and keyed stock-Orleans coexistence are implemented; full gates: RPC 173 passed / 1 skipped and Security 12 passed.

---

## Stage 2 — Validate, round 1 (Opus 4.8, extended thinking)

Report path: `openspec/changes/add-observer-support/reviews/validation-1.md`

--
Read WP1.9 in `granville/ROADMAP.md`, the OpenSpec change
`openspec/changes/add-observer-support/`, and the published
`openspec/specs/rpc-client-resilience/spec.md` (this change amends its re-registration
requirement). Adversarially review commits (identify them yourself via `git log
--oneline` — they're the most recent commits on this branch touching the relevant paths
for this stage) against that spec. Your job is to find what's wrong, not to summarize
what's right: hunt for correctness bugs, race conditions, security holes in the
server→client dispatch path (can a malicious or confused server invoke arbitrary client
objects or methods?), behavior the spec promises but the code doesn't deliver, and
missing test coverage. Stress the edges: observer callback racing
unsubscribe/disconnect, reconnect racing a callback in flight, a client that
re-registers twice, server-side registry leaks under connection churn, callbacks to a
client whose receive path is saturated, and observer invocation from inside a grain turn
(deadlock hunt against WP1.5's serial-turn queue). Build the solution, run the test suite
under `test/Rpc/`, and write at least two new tests that attempt to break the change.
Report findings ranked by severity; do not fix anything unless I ask. Save your full
findings verbatim to
`openspec/changes/add-observer-support/reviews/validation-1.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** Validation found eight observer security/lifecycle/reconnect defects; added two adversarial tests; RPC 175 passed / 1 skipped and Security 12 passed.

---

## Stage 3 — Fix pass, round 1 (Fable 5, high effort) — only if Stage 2 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.9 (`add-observer-support`). Read
`granville/docs/AI-PROMPTING-PLAN-2026-07.md` (fix loop), the OpenSpec change
`openspec/changes/add-observer-support/`, and the validator report at
`openspec/changes/add-observer-support/reviews/validation-1.md`. For each finding, in
order of severity: independently verify it before changing anything — the validator can
be wrong; reproduce the failure (write the failing test) or, if you cannot, mark it
disputed in the review file with your reasoning and move on. Fix confirmed findings with
tests; leave out-of-scope findings untouched but record them. Update the review file in
place with the disposition of every finding: fixed / rejected (why) / deferred (where
tracked). Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--

**Status: done.** All eight findings confirmed and fixed with regression tests; RPC 185 passed / 1 skipped, Security 12 passed, and strict observer spec validation passed.

---

## Stage 4 — Re-validate, round 2 (Opus 4.8, extended thinking) — only if Stage 3 ran

Report path: `openspec/changes/add-observer-support/reviews/validation-2.md`

--
Fresh review. Read `openspec/changes/add-observer-support/reviews/validation-1.md` (now
annotated with dispositions) and the fix commits (identify them yourself via `git log
--oneline` — look for a `Fix commits: <first-short-sha>..<last-short-sha>` line the fix
session should have prepended to the top of the review file; if that note is missing,
they're the most recent commits made since the prior review). For each original finding,
verify the claimed disposition: fixed items have a test and the test fails on the
pre-fix commit; rejected items' reasoning holds; deferred items are actually tracked.
Then check the fixes themselves for regressions, and do one more adversarial pass of
your own over the server→client dispatch path and the reconnect/registry races as if
this were a first review. Report anything that doesn't hold up; if all dispositions
verify and no new issues appear, say so plainly. Save your full findings verbatim to
`openspec/changes/add-observer-support/reviews/validation-2.md`.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Validation-2 found two new observer lifecycle/reconnect defects (plus one non-discriminating regression test); Stage 5 is required.

---

## Stage 5 — Fix pass, round 2 (Fable 5, high effort) — only if Stage 4 found real issues

--
Read `granville/ROADMAP.md`, `granville/docs/CRITICAL-REVIEW-2026-07.md`, and
`CLAUDE.md` first. Constraints: keep upstream Orleans files untouched unless unavoidable
(document any change in `granville/fork-maintenance/MODIFICATIONS-TO-UPSTREAM.md`);
Granville RPC uses keyed DI ("rpc") to coexist with Orleans; prefer PowerShell scripts
(`#!/usr/bin/env pwsh`); commit in logical chunks with conventional messages. Definition
of done: code + tests passing + a short summary of what changed and what you verified.

Fix pass for WP1.9, round 2 — this is the last automated round before this goes to a
human spec conversation, so be thorough, especially on any remaining
concurrency/security finding in the server→client path. Read
`openspec/changes/add-observer-support/reviews/validation-2.md` and the disposition
history in `validation-1.md`. For each round-2 finding: independently verify before
changing anything; reproduce with a failing test or mark disputed with reasoning; fix
confirmed findings with tests. Update `validation-2.md` in place with dispositions.
Commit in logical chunks. Then prepend a `Fix commits:
<first-short-sha>..<last-short-sha>` line (the actual short SHAs of the commits you just
made) to the top of the review file you just edited, so the next stage can find them
without being told.

When this stage is complete, mark it done: append a `**Status: done.** <one-line outcome>` line directly below this prompt's closing `--` in `granville/docs/AI-PROMPTS-2026-07.md`, and include it in your final commit.
--
**Status: done.** Fixed stale physical handshake acknowledgements and added a discriminating weak-target regression; V2-1 is documented for the required human lifecycle-contract decision.

## Stage 6 — Final verification (Opus 4.8, extended thinking) — only if Stage 5 ran

--
Fresh final verification of WP1.9. Read `openspec/changes/add-observer-support/reviews/validation-2.md`
and the Stage 5 `Fix commits:` range. Verify all dispositions and regression tests, rerun callback
delivery plus disconnect/reconnect registry races, and inspect the final-fix diff. Do not fix
anything. Record the result in validation-2.md; a failure stops the automated loop.

When this stage is complete, append a `**Status: done.** <one-line outcome>` line directly below this prompt and include it in the commit.

--
**Status: done.** Final WP1.9 verification passed: all dispositions hold, 33 ObserverTests plus five callback/reconnect race iterations and 12 Security tests are green; ready for human closure/archive review.

**If final verification fails: stop. Bring `validation-2.md` to a human
conversation rather than running a third round.**

---
---

*Generated 2026-07-08 from `granville/docs/AI-PROMPTING-PLAN-2026-07.md`; WP1.8 and WP1.9 added
2026-07-10 from WP1.8/1.9. If the plan changes (new work packages, different model
assignments), regenerate the affected package's stages here rather than hand-editing out of
sync.*
