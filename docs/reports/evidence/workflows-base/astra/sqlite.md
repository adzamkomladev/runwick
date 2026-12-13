## SQLite workflow review

Reviewed `v0.3.0` through `719dbfc3` against the workflow specification, delivery plan and acceptance cases. **I found release-blocking correctness issues**, including stale ownership, duplicate effects and runs that can become permanently stuck.

All source paths below are relative to `src/Runwick.Sqlite/` unless otherwise indicated.

## Standards — SQLite transactions, locking and migration

### 1. High — An expired attempt can reclaim ownership

`Store/SqliteWorkflowStore.cs:190,235,310`

Attempt A stalls before claiming the run. Its lease expires, and attempt B claims the same activation job. A resumes and passes the `owner_job == jobId` check, overwriting B's `owner_attempt`. A can now save checkpoints while B loses its fence.

The subsequent fence also checks only the workflow owner, allowing saves after lease expiry but before takeover.

**Fix:** Check the backing job's current attempt, running state and unexpired lease inside the claim and checkpoint transactions. Test reversed claim arrival with real leases.

**Confidence:** High. WF05, spec 24 §2.3, plan lines 310–314.

### 2. High — Ambiguous transactional commits can duplicate business writes

`Store/SqliteWorkflowStore.Steps.cs:32–43` and `Store/SqliteWorkflowStore.cs:348`

A transactional step commits its business write and checkpoint, but the commit acknowledgment fails. If the verification read also fails, the exception reaches `WorkflowContext.cs:445`, which retries the body. The second checkpoint silently encounters `ON CONFLICT DO NOTHING`, allowing the repeated business write to commit.

**Fix:** Treat inconclusive verification as an unresolved activation fault. Require a transactional checkpoint insertion to affect exactly one row, rolling back otherwise.

**Confidence:** High for the failure path. The commit fault was not injected. WF12, WF30, spec 24 §15.3.

### 3. High — Workflow writes bypass maintenance gates

`Store/SqliteWorkflowStore.cs:32–38` and `Store/SqliteWorkflowStore.Steps.cs:29`

After the initial handshake, an administrator puts the store into maintenance. An unmatched signal can still commit an inbox row. A transactional step can also commit its business rows and checkpoint. Neither path checks the current store metadata or application admission mode.

**Fix:** Apply the existing store identity, schema and admission gates inside every workflow write transaction, including transactional checkpoints.

**Confidence:** High. Spec 20 §4.1, WF21.

### 4. Medium — Writer contention bypasses retry and admission handling

`Store/SqliteWorkflowStore.cs:30–52`

The workflow writer calls `executor.WriteAsync` directly. A competing transaction held beyond the busy timeout produces a raw SQLite exception. Workflow controls bypass the normal retry budget, remaining-deadline calculation, lane semaphore and commit-outcome classification.

A burst of workflow calls can also accumulate in the writer queue beyond the configured concurrency limits.

**Fix:** Reuse `SqRunner`'s admission, busy retry, deadline and commit-error handling around the workflow transaction.

**Confidence:** High. Spec 20 §§4–5, WF11.

### 5. Medium — Migration 4→5 reuses audit IDs

`Sql/0005_workflows.sql:216–218`

The audit table rebuild copies surviving rows but loses the previous `AUTOINCREMENT` high-water mark.

I reproduced this using the actual migrations in SQLite 3.45.1.

| Before migration | Next audit ID after migration | Expected |
|---|---:|---:|
| IDs 1–3 retained | 4 | 4 |
| IDs 1–3 allocated, only 1 retained | 2 | 4 |
| IDs 1–3 allocated, all deleted | 1 | 4 |

An audit consumer tracking previously observed IDs can consequently miss new records.

**Fix:** Preserve the original `sqlite_sequence` value across the rebuild, including when the audit table is empty. Add both retention cases to the upgrade test.

**Confidence:** Confirmed by execution. WF21.

### 6. Medium — Retention exceeds the configured batch budget

`Store/SqliteStore.Retention.cs:124–127,182–209`

A batch configured for 100 root rows can expire 100 jobs and another 100 workflows. Workflow expiry deletes all associated results, inbox messages and history without accounting for their size. Large histories can monopolize SQLite's only writer and delay lease renewals.

**Fix:** Share the remaining row and detail-byte budgets across job and workflow expiry. Bound work for oversized individual histories.

**Confidence:** High. Spec 17 §4.1, WF13.

## Spec — Workflow correctness and recovery

### 7. High — Lost timer activations strand waiting runs

`Store/SqliteWorkflowStore.cs:471–474,733–767`

A run parks on a sleep or event timeout. Its delayed activation disappears or exhausts its execution budget before claiming the run. Recovery checks missing activation jobs only for `ready` and `running` runs. The run remains `waiting` indefinitely unless another intervention happens.

**Fix:** Persist the timer job association and repair missing or terminal timers for still-open due waits, rechecking under the writer lock.

**Confidence:** High. WF11, WF26, plan line 336.

### 8. High — An overdue run can start new effects

`Store/SqliteWorkflowStore.cs:182–239,396–453`

A worker starts processing a queued activation after the whole-run deadline, before the deadline job or recovery pass has latched abandonment. The claim reads `Due` but ignores it. The handler can perform a charge before its watcher observes the timeout. Park can similarly dispatch a child after the deadline.

**Fix:** Latch a due deadline under the claim and park locks before permitting ordinary execution or creating children.

**Confidence:** High. WF08, plan lines 325–335.

### 9. High — Signal deduplication is lost across continuation

`Store/SqliteWorkflowStore.cs:547–554,582`

A signal is accepted and consumed, but the producer loses its reply. The workflow continues as new. A retry through the business ID reaches the successor, whose inbox contains only previously unconsumed messages. The same message ID is accepted again and can satisfy a second read.

**Fix:** Retain chain-wide message-ID deduplication records independently of payload transfer.

**Confidence:** High. WF25, plan line 318.

### 10. High — A fork can compensate the source's effects

`Store/SqliteWorkflowStore.Control.cs:253–258,296–325`

A completed charge is inherited by a fork. The copied step appears to be an ordinary succeeded step belonging to the fork. Both runs can independently request compensation for that charge, potentially issuing two refunds.

**Fix:** Record inherited step provenance and reject compensation of inherited effects.

**Confidence:** High. WF32, plan line 364.

### 11. High — A rerun can silently skip a required undo

`Store/SqliteWorkflowStore.Control.cs:202,218–220,328`

A charge succeeds, its compensation saves a successful `refund` undo step, and an operator reruns from the charge. The new charge executes with a new generation. The old successful undo checkpoint remains.

A subsequent compensation can replay that old `refund` result and mark the new charge undone without issuing another refund. `WorkflowContext.cs:325–351,884–902` scopes the completion marker by target generation but reuses ordinary undo-step identities.

**Fix:** Scope undo checkpoints and waits by target step ID and target generation, or supersede the corresponding undo history when invalidating its target.

**Confidence:** High. WF34, spec 24 §§13.5–13.6.

### 12. High — Recovery skips orphaned compensations

`Store/SqliteWorkflowStore.cs:64,753`

A completed run enters compensation. Its activation disappears or fails before settling. Recovery identifies the orphan but immediately skips it because `Closed(run)` treats a compensating run with a terminal prior state as closed.

Compensation can remain `requested` forever.

**Fix:** Use the actual execution state for orphan repair. Keep the prior-state check for signal and abandonment eligibility.

**Confidence:** High. WF34, spec 24 §11.

### 13. High — Abandoned waits can consume cleanup signals

`Store/SqliteWorkflowStore.cs:610–622,685–692`

A workflow is cancelled while waiting for an event. Its cleanup parks on the same event address. Abandonment left the original wait open, so the next signal resolves the older wait and consumes the message. Cleanup resumes, finds its own wait unanswered and parks again.

**Fix:** Retire abandoned ordinary waits before cleanup begins, or restrict delivery to the active execution phase's waits.

**Confidence:** High. WF08, spec 24 §8.

### 14. High — Job retention can destroy an undelivered child outcome

`Store/SqliteStore.Retention.cs:297–314` and `Store/SqliteWorkflowStore.cs:709–726`

A child job succeeds while workflow recovery is unavailable. Job-history cleanup subsequently deletes it despite the outstanding `wf_child_jobs` link. Recovery later interprets the missing job as `workflow_child_failed`.

**Fix:** Exclude jobs with outstanding workflow child links from history purge until their outcomes have been delivered.

**Confidence:** High. WF09, WF13.

### 15. High — Workflow audit visibility ignores queue scope

`Store/SqliteStore.Management.cs:225–234,299–315` and `src/Runwick/Management/ManagementSession.cs:547,605–611`

A caller has `Audit.Read` and `Workflows.Read` scoped to queue A. `SeesWorkflows` returns true for any workflow grant, so audit reads and counts include workflow activity on queue B, including run IDs, actors and reasons.

**Fix:** Pass the permitted workflow queue set into both audit queries and enforce visibility before pagination and aggregation.

**Confidence:** High. WF14, spec 24 §§17.1 and 18.1.

### 16. Medium — Recovery scans the entire application twice per pass

`Store/SqliteWorkflowStore.cs:738–746`

The recovery cursor orders by `run_id`, while the available application index orders by `(application, created_at, run_id)`.

`EXPLAIN QUERY PLAN` on the migrated schema confirmed that both page queries search the application index and build a temporary ordering structure. The 100-row limit does not bound the number of rows examined.

**Fix:** Add an `(application, run_id)` index and a query-plan regression test. I verified that this changes both inner queries to indexed range searches on `run_id > @cursor`.

**Confidence:** Confirmed query plans. WF22.

### 17. Medium — Activation and management reads load unbounded payload history

`Store/SqliteWorkflowStore.cs:239,267–287` and `Store/SqliteWorkflowStore.Management.cs:102–150`

Every claim loads all step results and all inbox payloads, including consumed messages, while holding the writer lock. Management reads also materialize these values before returning individual pages.

At the documented limits, 10,000 step results alone can approach 2.44 GiB. Inbox growth has no corresponding aggregate bound.

**Fix:** Enforce aggregate history limits, load only required payloads, and page management queries in SQL. Move replay history loading off the writer where a consistent fenced snapshot permits it.

**Confidence:** High. WF22, WF42.

### 18. Medium — Fork copies waits that the specification excludes

`Store/SqliteWorkflowStore.Control.cs:259–266`

A fork inherits resolved sleeps, child results and timed-out event reads. A handler replaying the fork can immediately reuse an old timeout or skip a sleep that should occur independently.

**Fix:** Remove the wait-copy statement and retain only the permitted inherited checkpoints.

**Confidence:** High. Spec 24 §13.5.

## Outbox and test coverage

No workflow-specific changes exist in `src/Runwick.Outbox.Sqlite` in this diff. I found no separate serious defect in its existing staging or delivery identity handling.

Two acceptance gaps remain.

- **Medium — `tests/Runwick.Outbox.Tests/WorkflowOutboxTests.cs:23–48`.** Both source types are exercised against PostgreSQL only. Add SQLite destination coverage with lost delivery acknowledgments and redelivery. **High confidence.** WF12.
- **Medium — `tests/Runwick.Sqlite.Tests/SqliteWorkflowTests.cs:190–207`.** The upgrade test claims to preserve jobs but seeds only an application-control row. Seed actual jobs, receipts and audit rows, then verify their contents and audit sequence after upgrade. **High confidence.** WF21.

## Verification

I reviewed the specified diff and surrounding implementation, executed the migration SQL in memory, and inspected recovery query plans before and after the proposed index. I did not run the .NET integration suite or inject process failures. No files were edited.

**Summary:** Six SQLite standards findings, twelve workflow-spec findings and two coverage gaps. The highest priorities are ownership fencing, transactional-step resolution, timer recovery and compensation correctness.