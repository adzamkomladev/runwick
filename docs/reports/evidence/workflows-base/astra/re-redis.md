# Redis workflow fixes review

**I would block release.** The lease fence and child-outcome fixes are substantial improvements, but the merged changes introduce a queue-permission bypass, a duplicate-effect risk during fork, and a way to strand compensation permanently.

Reviewed `2e9ba984 → 570a00a6`, including the workflow specification, acceptance plan, Lua scripts, retention, indexes, engine integration and tests.

**Of the 17 earlier Redis findings, 11 are fixed, four are partial and two remain missing.**

This was a static review. I made no file changes and did not run the integration suite. `git diff --check` passed. Paths below are relative to `src/Runwick.Redis/` unless otherwise indicated. Confidence is high unless marked otherwise.

## New defects and regressions

### N1. High — Fork bypasses queue authorization

`Store/RedisWorkflowStore.Control.cs:264`  
`src/Runwick/Management/ManagementSession.Workflows.cs:39–46,925–929`  
`src/Runwick/Workflows/WorkflowControl.cs:199–201`

A caller has permission to fork a run on queue A and start workflows only on queue B. The management host uses B as its activation queue, so authorization succeeds.

`WorkflowControl` constructs the new run on B. Redis then overwrites its queue with the source's queue A. The caller has started work on A without permission.

**Smallest fix:** Remove `Queue = d.Queue` from the Redis fork construction. Keep the queue supplied by `WorkflowControl`. Add a cross-queue authorization test that checks the stored destination and activation job.

Violates spec 24 §17.1.

### N2. High — Fork can repeat an outstanding external effect

`Store/RedisWorkflowStore.Control.cs:276–278,445–457`  
`Store/RedisWorkflowStore.cs:784–787,1479–1490`  
`src/Runwick/Workflows/WorkflowContext.cs:450–465,539`

Two parallel steps run. Step A saves its new `pending` checkpoint, charges a customer and stalls before saving success. Step B completes.

An operator forks at B. A's preliminary timestamp precedes B's completion, so the parallel-cut check permits the fork. The fork copies A in `pending` state.

Replay executes pending steps again. The fork has a different run ID and therefore a different idempotency key. The charge can happen twice.

**Smallest fix:** Reject a fork that would inherit any pending effect. Apply the same blocker to preview and execution.

Violates WF32 and spec 24 §§2.5, 13.5.

### N3. High — Cancellation can strand compensation permanently

`Store/RedisWorkflowStore.cs:740–747,852–877,936–949,1159`  
`src/Runwick/Workflows/WorkflowContext.cs:1132–1135`

A run in `needs_attention` starts compensation. Its undo workflow parks awaiting a child job. An operator cancels the run.

Cancellation retires every open wait, including the compensation's child wait. The next activation runs compensation first. The undo encounters that retired wait and suspends on it. Park persists a waiting run with no open child wait.

The child's eventual completion cannot wake it because `AnswerParentAsync` requires an open wait. Neither the compensation nor the cancellation cleanup can finish.

**Smallest fix:** Distinguish normal, cleanup and compensation waits in storage. Retire only normal waits when latching abandonment, allowing the active compensation to finish before cleanup.

Violates spec 24 §§8, 13.5.

### N4. Medium — A completed run can acquire a false timeout

`Store/RedisWorkflowStore.cs:692–697`  
`Store/RedisWorkflowStore.Control.cs:424–426,481–491`

A run completes before its deadline. After that deadline passes, an operator requests compensation.

The compensation claim latches `timed_out` without checking whether the prior state was terminal. Compensation restores `completed` but leaves `AbandonReason` set. A later rerun is refused as `active_cleanup`, although no cleanup is active.

**Smallest fix:** Exclude `Closed(d)` from the claim's deadline-latching condition, as the recovery path already does.

Violates spec 24 §13.5.

### N5. Medium — Fork bindings use the obsolete start fingerprint

`Store/RedisWorkflowStore.Control.cs:264–270`  
`Store/RedisWorkflowStore.cs:611–617`  
`src/Runwick/Workflows/WorkflowDefinition.cs:200–203,318–320`

The engine now calculates a start fingerprint over input, version, queue and timeout. Redis still binds a fork using `InputDigest`, which hashes only the input.

A producer subsequently starts the same workflow under the fork's business ID with identical input, version, queue and timeout. Its fingerprint differs and Redis incorrectly returns `workflow_start_conflict`.

**Smallest fix:** Calculate `WorkflowValues.StartDigest` using the fork's effective input, version, destination queue and timeout before binding it.

Violates spec 24 §3.

### N6. High — Runtime Redis profile failures still allow some workflow creation

`Store/RxRunner.cs:165–168`  
`Store/RedisWorkflowStore.cs:204`  
`Store/RedisWorkflowStore.Control.cs:39`

An already-running host detects that Redis has lost its required persistence profile. The runner blocks creation operations on the Producer and Admission lanes.

A fork uses the Background lane. A park creating a child job uses Settlement. Both can still dispatch work while `ProfileFailure` is set, despite now carrying the creation gate.

**Smallest fix:** Apply the runtime profile refusal to every creation-gated operation regardless of lane.

Violates spec 22 §2.3. This is an incomplete integration of the creation-gate fix.

### N7. Medium — Workflow reads remain available during application maintenance

`Lua/ops/wf_read.lua:14–16`  
`Lua/prelude.lua:976–986`

An already-connected caller reads workflow details after the application enters maintenance. `U.read_gate` checks store mode, but `wf_read` never checks `m.admission`.

The ordinary management reader performs that additional check at `Lua/ops/mread.lua:6`.

**Smallest fix:** Apply the same application-maintenance refusal in `wf_read`.

This predates the fixes and contradicts the new store-gating claim in spec 24's Changes section.

### N8. Medium — Audit filtering can make one Redis script decode enormous amounts of workflow data

`Lua/ops/mread.lua:18–21,345–365,409–420`  
`Store/RedisWorkflowStore.cs:1403`

A queue-restricted audit reader requests statistics covering 5,000 workflow audit records. Each record requires loading and JSON-decoding its run document merely to discover the queue.

That document contains the workflow result, which may be 256 KiB before Base64 encoding. Thousands of such documents can require more than a gigabyte of processing inside one Redis script, blocking unrelated work. Even callers with no workflow queues take this path.

**Smallest fix:** Store the immutable workflow queue directly on the audit record or in a separate small field. Immediately reject workflow rows when the authorized queue set is empty.

Violates the bounded-query requirement in spec 24 §17.2. Confidence is high in the data-volume calculation, medium in the operational severity without measurements.

## Earlier findings — Standards

| # | Severity | Verdict | Verification |
|---|---|---|---|
| 1 | High | **Partial** | `RedisWorkflowStore.cs:204`, `RedisWorkflowStore.Control.cs:39`. Job-creating transitions now use `c`, preventing dispatch during drain and checking capabilities. Pending wakes still need work, as described below. |
| 2 | High | **Fixed** | `RedisWorkflowStore.cs:322`, `RedisStore.cs:177–181,283–294`. A workflow read at revision 150 now updates the remembered maximum. A restored primary at 120 fails the continuity check. |
| 3 | Medium | **Fixed** | `Lua/ops/wf_commit.lua:73–77`. A delayed staged Finish now fails at or after its deadline, even when the job lease is still valid. The check precedes the finish and workflow writes. |
| 4 | High | **Partial** | `RedisWorkflowStore.cs:644,1044`, `Lua/ops/wf_read.lua:23–24`. Direct signal deduplication uses a keyed inbox lookup. Claims and several other paths still load entire histories. |
| 5 | Medium | **Partial** | `RedisStore.Retention.cs:30–50`, `RedisWorkflowStore.Management.cs:583–599`, `Lua/ops/cleanup.lua:111,244–263`. Normal successful batches share row counts and record combined totals. Byte accounting and crash consistency remain incorrect. |

### 1. Drain still loses the opportunity to retain a pending wake

`Store/RedisWorkflowStore.cs:499–504,1040–1109`  
`Lua/prelude.lua:573–575`

A matching signal reaches a parked run during drain. The signal stages a wake, so the entire commit uses `c` and is refused. No inbox message or pending wake is retained. The producer must retry after reopening.

The original creation bypass is closed, but the delivery plan explicitly requires retaining pending facts during drain.

**Smallest fix:** Persist the eligible wake and inbox change without dispatch during drain. Have recovery dispatch the pending activation after reopening. Also address N6.

### 4. History reads are still unbounded

`Store/RedisWorkflowStore.cs:354–360,644,750–760,830,842,1044`  
`Store/RedisWorkflowStore.Management.cs:428–432`

A run accumulates thousands of large step results, consumed messages or superseded records. Every claim and reload requests `Parts.All`, leading to multiple `HGETALL` calls and complete deserialization.

Direct signals avoid the inbox history but still read all waits, including completed child results. Management signals additionally read the entire run before validation.

**Smallest fix:** Maintain compact attempt counters, an open-wait/address index and a pending-message index. Load replay results through byte-bounded reads under a consistent revision.

The acknowledged claim-load deferral is real. Its scope also includes waits, inbox payloads, attempts and superseded history.

### 5a. The detail-byte budget is still exceeded

`Store/RedisWorkflowStore.Management.cs:583–589`  
`Lua/ops/cleanup.lua:100–113`

Two workflows with tiny inputs and results each contain 800 KiB of step results. Both can expire under a 1 MiB budget because only the input and final result are counted.

There is a second problem. With a 64 KiB budget, a workflow can consume 40 KiB and the first job can consume another 40 KiB. Lua grants its own first-item exception despite the workflow already using that exception.

**Smallest fix:** Maintain accurate per-run detail-byte totals covering step results and inbox payloads. Pass whether the workflow phase already expired an item into Lua, so only the first item of the whole batch may exceed the budget.

Violates spec 24 §17.6 and spec 17 §4.1.

### 5b. Cleanup progress is still vulnerable to interruption

`Store/RedisStore.Retention.cs:35–45,72–74`  
`Store/RedisWorkflowStore.Management.cs:568–600,628–644`

The workflow phase successfully deletes ten runs. The process dies before calling `cleanup.lua`. Those runs have disappeared from the expiry index, but their ten deletions never reach progress or the daily summary.

A related failure occurs during drain. Workflow expiry commits under `d`, then the cleanup operation under `n` is refused.

**Smallest fix:** Apply the cleanup gate to workflow expiry and persist the deletion count atomically with each expiry, or use a recoverable batch record that the final cleanup script consumes exactly once.

Violates spec 17 §§4.1–4.2.

## Earlier findings — Workflow specification

| # | Severity | Verdict | Verification |
|---|---|---|---|
| 6 | High | **Fixed** | `RedisWorkflowStore.cs:595–596,657–666`, `Lua/ops/wf_commit.lua:36–41`. A stale attempt cannot reclaim ownership or checkpoint after lease expiry. Lua rechecks the current attempt, running state and lease at commit. |
| 7 | High | **Fixed** | `Lua/ops/wf_commit.lua:80–97`. Dispatch reuse now substitutes the actual job ID in the child link and wait. An already-linked job is refused before publication. |
| 8 | High | **Fixed** | `RedisWorkflowStore.cs:1218–1234`, `Lua/ops/retry.lua:25–40`. Recovery rereads the child outcome and guards its revision. An intervening retry changes that revision and forces another decision. |
| 9 | High | **Fixed** | `Lua/ops/cleanup.lua:145,149–153`. A terminal child with an outstanding `wf:kids` link survives job-history cleanup until delivery consumes that link. |
| 10 | High | **Fixed** | `RedisWorkflowStore.cs:1256–1287`. Recovery distinguishes terminal state from compensation of a terminal run. A missing compensation activation is replaced. N3 and N4 identify separate regressions. |
| 11 | High | **Partial** | `RedisWorkflowStore.Control.cs:276–278,325–328`. Inherited successful steps retain provenance and cannot be compensated by the fork. Pending effects remain unsafe, as described in N2. |
| 12 | High | **Fixed** | `RedisWorkflowStore.Management.cs:575–580`. Parent and successor reads now establish CAS guards. A concurrent parent rerun invalidates the child-expiry decision. |
| 13 | Medium | **Fixed** | `RedisWorkflowStore.Management.cs:535–545,613–645`. Protected runs advance a persistent per-class cursor. A later batch reaches eligible runs beyond the original 20,000-member boundary. |
| 14 | Medium | **Missing** | `RedisWorkflowStore.Management.cs:161–170,326–346,359–384`. Cell registry and cardinalities remain separate reads without revision validation. |
| 15 | Medium | **Fixed** | `RedisWorkflowStore.cs:910–921`. Re-parking an existing retry recomputes the minimum due time from all open stored waits and records the replacement timer job. |
| 16 | Medium | **Fixed** | `RedisWorkflowStore.Management.cs:75–80,113–131`. Index entries now use tuples. A multiline error code remains part of its complete cell key. |
| 17 | Medium | **Missing** | `RedisWorkflowStore.Control.cs:504–550`. Queue filtering improved, but the original candidate truncation and first-attribute race remain. |

### 14. Exact counts remain inconsistent across reads

A run moves from the only ready cell into a previously nonexistent running cell after the registry read. The ready count is then zero, and the running cell is absent from the queried registry. The result incorrectly reports zero runs.

Movement between count chunks can also count the same run twice.

**Smallest fix:** Read the registry and counts in a single bounded script, or validate an index revision across the reads and retry within the query budget.

The deferral is confirmed. Recording revisions through `Seen` does not provide snapshot consistency.

### 17. Attribute lookup still silently truncates results

The first 5,000 index candidates belong to queues outside the caller's scope. Candidate 5,001 belongs to an authorized queue. Lookup returns an empty result.

The equivalent failure remains for a second attribute. A concurrent change to the first attribute can also produce a false match because `pairs.Skip(1)` excludes it from revalidation.

**Smallest fix:** Page the index within the query budget, revalidate every attribute and queue together, and return `statement_timeout` when the budget prevents a complete answer.

The deferral is confirmed.

## Engine and store merge

### `StoreOutcomeUnknownException` handling — Correct

`src/Runwick/Workflows/WorkflowContext.cs:629–638,710–713,243–246`  
`src/Runwick/Workflows/WorkflowActivationHandler.cs:222–247`  
`Store/RedisWorkflowStore.cs:207–212`

An unresolved step transaction escapes the ordinary retry conversion, reaches the fatal invocation outcome and is rethrown by `Fault`, including on the last execution. The worker does not immediately rerun the uncertain body or convert that uncertainty into a terminal workflow failure.

The permanent-failure handling and ownership-loss handling survive the merge. Redis also records an uncertain staged completion for receipt resolution.

I found no direct regression in these merged exception branches. Redis has no caller-transaction support of its own.

### Other acknowledged deferrals

| Item | Severity | Verification and smallest fix |
|---|---|---|
| Engine 7 — Wait metrics | Medium | `src/Runwick/Workflows/WorkflowTelemetry.cs:49–55`. A paused wake resumed later can lose its metric because resolution time differs from eligibility time. Return the actual resolved wait IDs with the claim. **Still deferred.** |
| Edges 7 — Dependencies after a crash | Medium | `src/Runwick/Workflows/WorkflowContext.cs:122–145,464,695–699`. A parked retry now preserves its original dependencies. A new operation after replay may still inherit additional delivered siblings. Preserve continuation-specific dependencies if exact reconstruction is required. **Partial, documented in §19.8.** |
| Management signal binding | High | `src/Runwick/Management/ManagementSession.Workflows.cs:815–819,866–873`, `Store/RedisWorkflowStore.cs:1040–1044,1078–1086`. Another signal can close the displayed wait between validation and commit. The operator's signal can then be buffered for a later wait. Carry the expected wait ID, correlation and revision into the guarded transition. **Still deferred.** |

## Test coverage

### High — New replay-data test cannot pass the lease fence

`tests/Runwick.Harness/Workflows/WorkflowStoreDataTests.cs:31–35`  
`tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:789`  
`Store/RedisWorkflowStore.cs:659–664`

The test starts a workflow without starting a worker, generates a random attempt ID and calls `ClaimAsync`. The activation job is still pending and has no corresponding running attempt.

The new fence correctly returns null. `Assert.NotNull` fails before the test checks pending-step replacement, retry deadlines or wait digests.

**Smallest fix:** Reserve and begin a real activation using `WorkflowLeases.TakeActivationAsync`, as the updated Redis limit test does at lines 639–641.

This is a deterministic integration-test defect identified by inspection.

### Medium — Earlier interruption coverage gap remains

`tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:579–619`

The test still exercises twelve signal write positions and accepts either `Accepted` or `Duplicate` on resend. It does not cover every publication boundary, staged Finish, park, continuation or the new multi-commit retention path.

**Smallest fix:** Extend fault injection through final publication for each transition and assert the exact durable outcome. Include interruption between workflow expiry and progress publication.

WF11 remains incomplete.

### Low — Earlier upgrade coverage gap remains

`tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:684–702`

The upgrade test still creates layout 3 by changing metadata stamps on a layout-4 database. It cannot establish compatibility with actual released layout-3 data or recovery after a partially completed multi-application migration.

**Smallest fix:** Use a genuine prior-release fixture and interrupt migration between applications. Verify incompatible readers refuse access and migration resumes safely.

WF21 remains incomplete.

---

**Release recommendation:** Fix the fork permission mismatch, pending-effect inheritance, compensation retirement, runtime profile gating and retention accounting before release. Repair the replay-data test before treating the new safety suite as evidence of correctness.