Reviewed `v0.3.0 → 719dbfc3` against the brief, workflow specification and acceptance plan. **I found release-blocking correctness issues**, particularly around ownership, child delivery and recovery.

This was a static review. I did not edit files or run the integration suite. Paths below are relative to `src/Runwick.Redis/` unless otherwise stated. All findings have high confidence unless marked otherwise.

## Standards

### 1. High — Workflow creation bypasses drain

`Store/RedisWorkflowStore.cs:202`, `Store/RedisWorkflowStore.Control.cs:39`, `Lua/prelude.lua:574`

Every workflow commit uses gate `d`, which permits settlement during drain. An already-connected producer can start a workflow after drain begins. Fork, resume and signal can also enqueue activations. The creation capability checks are skipped too.

**Fix:** Use the creation gate for new work. During drain, persist eligible wakes without dispatching them and let recovery dispatch them after reopening.

Violates spec 03 §10.2, spec 23 §3.1 and WF26.

### 2. High — Workflow reads bypass history-discontinuity detection

`Store/RedisWorkflowStore.cs:302–314`, `Store/RedisStore.cs:177–181,283–294`

`wf_read` returns the application revision, but the workflow store discards it. Suppose this process last recorded revision 100 through an ordinary read and subsequently observed workflow progress at revision 150. A restored primary at revision 120 passes the continuity check, even though the process has observed later history.

**Fix:** Expose the existing `Seen` helper internally and record `reply[2]` on every successful workflow read.

Violates spec 22 §2.4.

### 3. Medium — Staged Finish ignores its command deadline

`Store/RedisWorkflowStore.cs:202,276`, `Lua/ops/wf_commit.lua:52–54,77–80`

The outer operation has an unlimited deadline. The staged Finish deadline is used only to calculate receipt retention. With the default 60-second lease and 30-second command lifetime, a delayed commit can apply after the Finish command expired while its job lease remains valid.

**Fix:** Check the embedded Finish deadline against `NOW` before calling `U.finish_job`, or give the outer operation that deadline.

Violates the Finish command protocol and spec 08 §8.1.

### 4. High — Unbounded history reads on the signal and activation paths

`Store/RedisWorkflowStore.cs:345–361,620,964`, `Lua/ops/wf_read.lua:23–24`

Every signal reads the entire inbox, including consumed payloads, before checking for duplicate message IDs. Claims also load all steps, attempts and superseded records. A run with thousands of valid 64 KiB messages can make a single duplicate signal transfer hundreds of MiB and block unrelated Redis traffic.

**Fix:** Use keyed duplicate checks, maintain a pending-message index and load history through byte-bounded reads. Keep compact attempt counters separately from superseded result bodies.

Violates the delivery plan at line 306 and WF22.

### 5. Medium — Cleanup exceeds its budget and records incorrect progress

`Store/RedisStore.Retention.cs:31–42`, `Lua/ops/cleanup.lua:243–254`

A batch that expires 100 jobs can then expire 100 additional workflow runs. The workflow phase receives the full row allowance again and no detail-byte allowance. Redis has already recorded the job-only progress, so workflow deletions disappear from retention totals and daily summaries.

**Fix:** Share the remaining row and byte budgets between phases and include workflow deletions in the stored progress and caught-up decision.

Violates spec 17 §§4.1–4.4.

## Spec

### 6. High — A stale activation can take ownership back

`Store/RedisWorkflowStore.cs:617–628,675–680`, `Lua/ops/wf_commit.lua:18–23,52–54`

Attempt A starts a claim and stalls. Its lease expires. Attempt B claims the same activation job. A resumes, encounters a CAS conflict, rereads B's ownership and qualifies as a retake because `OwnerJob` matches. A can overwrite B's owner and save checkpoints.

The job lease is checked only when finishing. The existing fence test checks stale saves after a retake, but never attempts a stale **claim**.

**Fix:** Validate the backing job's current attempt, running state and unexpired lease inside Lua for claims and worker checkpoints. Reject stale attempts before changing workflow ownership.

Violates spec 24 §2.3 and the delivery plan at lines 310–314.

### 7. High — Reused child jobs are recorded under nonexistent IDs

`Store/RedisWorkflowStore.cs:473–478,830–835`, `Lua/ops/wf_commit.lua:56–59`

A child job with an active or window uniqueness selector can reuse an existing job. `Stage` returns the proposed ID, while `U.dispatch_core` returns the actual existing ID. The commit script discards that result and stores the proposed ID in the wait and `wf:kids`. Recovery finds no such job and reports child failure.

**Fix:** Use the actual dispatch result when creating child links and waits. Account for multiple parents if reuse is supported, or explicitly refuse reuse before committing the park.

Violates spec 24 §9 and WF09.

### 8. High — Child recovery delivers stale outcomes

`Store/RedisWorkflowStore.cs:1118–1140`, `Lua/ops/wf_commit.lua:21–22`

Recovery observes a failed child. An operator retries it successfully before recovery commits. Recovery checks only the `wf:kids` link, consumes it and delivers the earlier failure while the child is running again. The later success cannot reach the parent.

**Fix:** Guard the child's observed generation and terminal state in Lua alongside the link. On conflict, reread the child outcome before deciding again.

Violates spec 24 §11's requirement that every repair recheck its condition.

### 9. High — Job retention can erase an undelivered child outcome

`Lua/ops/cleanup.lua:132–155`, `Store/RedisWorkflowStore.cs:1106,1137–1139`

A child succeeds while workflow recovery is unavailable. Job history cleanup eventually deletes the job because its retention predicate ignores `wf:kids`. When recovery resumes, the missing job is interpreted as a failed child.

**Fix:** Protect jobs with outstanding `wf:kids` links from history purge, or persist the terminal outcome in the link before deleting the job.

Violates the delivery plan at line 301 and WF13.

### 10. High — Recovery skips stranded compensation activations

`Store/RedisWorkflowStore.cs:52,1176–1179`, `Store/RedisWorkflowStore.Control.cs:343–347`

Compensating a completed run sets `PriorState` to `completed` and makes the run ready. If its activation disappears or exhausts its executions, recovery discovers the orphan through `wf:ix:act` but returns immediately because `Closed` considers that compensating run closed.

The compensation remains requested indefinitely.

**Fix:** Separate the condition for refusing normal signals from the condition for skipping activation repair. Permit repair of active compensation.

Violates spec 24 §§11, 13.5 and WF34.

### 11. High — Forked runs can undo effects owned by the source

`Store/RedisWorkflowStore.Control.cs:275–278,316–338`

A source run completes a compensatable charge. A fork inherits that successful step as an ordinary generation-one step. Both runs can subsequently request compensation. The different run IDs give the two undo operations different idempotency keys, potentially refunding the same charge twice.

**Fix:** Persist inherited-step provenance and reject compensation of inherited effects.

WF32 explicitly requires “No duplicated ownership, inherited approval authority or undo of a source effect.”

### 12. High — Detail expiry does not guard the parent it depends on

`Store/RedisWorkflowStore.Management.cs:550–565`

Cleanup reads a completed child and its completed parent. The parent is rerun before the expiry commit. `DocsAsync` adds no CAS guard for the parent, so the child deletion still commits while its parent is open.

**Fix:** Read the linked parent and successor through the guarded run reader during the final eligibility check.

Violates spec 24 §§16.2, 17.6 and WF13.

### 13. Medium — Retention can permanently starve eligible runs

`Store/RedisWorkflowStore.Management.cs:532–545`

Every expiry batch starts at the beginning of `wf:ix:done` and examines at most 20,000 members. If the oldest 20,000 are protected children or failed runs retained indefinitely, later eligible completed runs are never reached. The batch can still report completion.

**Fix:** Persist a per-class sweep cursor, advance it over skipped members and report incomplete until the sweep reaches its end.

Violates spec 24 §17.6 and WF13.

### 14. Medium — Exact counts can omit or double-count runs

`Store/RedisWorkflowStore.Management.cs:166–175,332–351,364–389`

The cell registry and cell counts are read in separate scripts without checking the returned revisions. If the only ready run moves into a previously nonexistent running cell between those reads, the count returns zero. Changes between count chunks can also count the same run twice.

**Fix:** Read the registry and cardinalities in one bounded script, or validate a workflow-index revision across the reads and retry within the query budget.

Violates spec 24 §17.2 and WF42.

### 15. Medium — Re-parking an existing wait loses its overdue index entry

`Store/RedisWorkflowStore.cs:557–567,812–815`, `Store/RedisWorkflowStore.Management.cs:115–118`

Two parallel steps request retries at different times. The first timer wakes the run, clearing `NextDueAt`. Replay suspends again on the second, already-stored retry wait. Park skips that existing wait, so its due time is never restored.

The run is waiting with a live timer but absent from `wf:ix:due`.

**Fix:** Recompute `NextDueAt` from all open stored waits whenever a run enters `waiting`.

Violates spec 24 §§19.2, 19.7.

### 16. Medium — An error code containing a newline corrupts cell membership

`Store/RedisWorkflowStore.Management.cs:48–49,80,123–133`

An application can throw `PermanentJobFailureException` with a multiline code. The cell encoding correctly length-prefixes it, but the index bookkeeping later splits the combined key and member at the first newline. It writes the member into a truncated cell key while registering the full cell name.

The run then disappears from filtered lists and counts.

**Fix:** Represent index entries as `(key, member)` tuples instead of concatenating them with a delimiter.

Violates spec 24 §19.7.

### 17. Medium — Attribute lookup silently returns incomplete results

`Store/RedisWorkflowStore.Control.cs:516–547`

If 5,001 runs match the first attribute and only candidate 5,001 matches the second, lookup returns an empty result. It cannot distinguish an exhausted search budget from a genuine absence. It also never rechecks the first attribute while reading the others.

**Fix:** Page within the query budget, recheck all attributes together, and return `statement_timeout` if the budget prevents a complete answer.

Violates spec 24 §§14.4, 17.2 and WF44.

## Hash slots, upgrade and test coverage

**No serious hash-slot defect found.** Workflow reads and writes derive keys from the application metadata prefix, including job dispatch and the sorted-set indexes.

**No serious defect found in the normal offline layout 3 → 4 upgrade.** The migration checks the old manifest, refuses pending intents and updates application metadata before publishing the new store layout.

Two additional test gaps remain.

- **Medium — `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:581–621`.** The interruption test covers only twelve signal write positions and accepts either `Accepted` or `Duplicate` on resend. It does not establish every write boundary or exercise park, continuation, staged Finish receipts and control commits. Extend fault injection through the final publication and verify the exact stored outcome for each transition. WF11.
- **Low — `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:687–705`.** The upgrade fixture constructs layout 3 by changing stamps on a layout-4 database. Add a genuine v0.3.0 fixture and interrupt migration after one of several applications has upgraded. Verify incompatible readers refuse access and rerunning finishes the migration. WF21.

**Summary:** Five standards findings, twelve workflow-spec findings and two coverage gaps. The most urgent corrections are the stale-owner claim, drain bypass, child outcome handling and retention fencing.