Reviewed `v0.3.0 → 719dbfc3` against the brief, workflow specification, delivery plan and acceptance cases. **I found release-blocking correctness issues**, including duplicated business writes, stale ownership, and permanently stranded workflows.

All file references below are relative to `src/Runwick.Postgres/Store/` unless otherwise specified.

## Standards and transaction safety

### 1. High — An ambiguous commit can duplicate business writes

`PgWorkflowStore.Steps.cs:34–45,51–53`, `PgWorkflowStore.cs:388–398`

A payment commits successfully, but the connection drops before acknowledgment. If the verification query fails or runs before the original commit becomes visible, `WorkflowContext.cs:445` retries the body. The second payment can commit because the checkpoint insert silently ignores conflicts.

**Smallest fix:** Serialize verification behind the run lock, propagate unresolved commits outside the body retry loop, and roll back transactional business writes when their checkpoint already exists. Add a lost-acknowledgment fault test.

**Confidence:** High. WF12, WF30, spec 24 §15.3.

### 2. High — An expired attempt can reclaim ownership

`PgWorkflowStore.cs:226,277–280,352–360`

Attempt A stalls before claiming. Its lease expires, and attempt B claims the same activation job. A then resumes. The retake condition checks only `owner_job`, so A can replace B's ownership. Separately, an expired owner can checkpoint before its replacement claims.

**Smallest fix:** Verify the backing job's current attempt, running state and unexpired lease under lock during claim and checkpoint. Test claims arriving in reverse order after lease recovery.

**Confidence:** High. WF05, delivery plan lines 310–314.

### 3. High — Workflow mutations bypass database maintenance gates

`PgWorkflowStore.cs:15–41,618–662`, `PgWorkflowStore.Steps.cs:17–31`

A producer completes its startup handshake. An operator subsequently puts the application into maintenance for backup. A signal to a ready or running run can still commit an inbox row because this path uses the cached handshake and never enters the database admission checks. Checkpoints have the same problem.

**Smallest fix:** Acquire and validate the existing store and application gates inside every workflow transaction, before workflow locks and mutations.

**Confidence:** High. WF21, spec 03 §10.1 and spec 23 §3.

### 4. High — Cancellation can leave a partially staged start

`PgWorkflowStore.cs:175–189`

The caller's transaction inserts the business binding. Cancellation arrives before activation staging finishes. The catch block passes the already-cancelled token to `RollbackAsync`. Npgsql checks cancellation before sending the rollback, so the caller can subsequently commit a binding without a run. Future identical starts return that nonexistent run ID.

**Smallest fix:** Roll back to the savepoint with `CancellationToken.None`, following the existing outbox staging implementation. Test cancellation between the binding insert and activation dispatch.

**Confidence:** High. Verified against the installed Npgsql 10.0.3 implementation. WF12, spec 24 §14.1.

### 5. High — Transaction-start time decides deadline races

`PgWorkflowStore.cs:102,158,650,669`

A signal begins before its cutoff, blocks on the run lock, and acquires it after the cutoff. PostgreSQL's `now()` still reports transaction-start time, so the late signal resolves the wait. A blocked finish can similarly defeat a whole-run deadline. A staged start inside a long-lived caller transaction can also inherit an already-expired deadline.

**Smallest fix:** Sample `clock_timestamp()` once after acquiring the relevant locks and use that decision time consistently.

**Confidence:** High. WF06, WF08, spec 04 C-10 and spec 24 §§2.2, 8.

### 6. Medium — Transactional steps bypass the producer connection budget

`PgWorkflowStore.Steps.cs:17–22`, `PgDataSources.cs:31–48,145`

Parallel transactional steps borrow work-pool connections without acquiring the producer semaphore. With the default configuration, 14 concurrent bodies can occupy the entire work pool, starving admission and background recovery. User SQL can also leave session settings on these connections because the pool disables connection reset.

**Smallest fix:** Enforce producer admission for these steps and isolate user transactions on connections whose session state is reset before reuse. Release the original connection before acquiring another for commit verification.

**Confidence:** High. WF22, spec 04 §9.

## Workflow specification

### 7. High — A lost timer can strand a workflow permanently

`PgWorkflowStore.cs:513–520,789–835`

A workflow parks on a sleep or event timeout. Its delayed activation exhausts executions before successfully claiming the run. The timer job ID was discarded, and recovery replaces jobs only for ready or running runs. Without a whole-run deadline, the workflow can remain waiting forever.

**Smallest fix:** Persist the timer job ID and reconcile overdue open waits whose timer is missing or terminal, rechecking under the run lock.

**Confidence:** High. WF26, delivery plan lines 316 and 336.

### 8. High — An overdue workflow can execute new effects

`PgWorkflowStore.cs:215–281,439–445`

A run starts while its queue is paused. Its deadline passes before workers resume. If the ordinary activation runs before the deadline activation or recovery pass, `ClaimAsync` ignores `row.Due` and invokes the normal handler. A payment can execute before the watcher notices the timeout. Park also checks only an already-latched reason.

**Smallest fix:** Latch a due whole-run deadline under the claim lock before returning the snapshot, and apply the same check before parking normal work.

**Confidence:** High. WF08, delivery plan lines 325–335.

### 9. High — Recovery skips orphaned compensation

`PgWorkflowStore.cs:93,814–817`, `PgWorkflowStore.Control.cs:332–335`

Compensating a completed run sets `prior_state = 'completed'` and makes the run ready. If its activation disappears or exhausts executions, recovery recognizes the orphan but skips it because `Closed(run)` treats the compensation as terminal. Compensation remains requested indefinitely.

**Smallest fix:** Exclude genuinely terminal runs from orphan repair while allowing active compensation to recover. Keep the existing signal and cancellation restrictions separate.

**Confidence:** High. WF34, spec 24 §§11, 13.5.

### 10. High — Retention can turn a successful child into a failure

`PgStore.Retention.cs:325–354`, `PgWorkflowStore.cs:766–784`

A child job succeeds while workflow recovery is unavailable. Ordinary job retention expires and eventually purges that job without checking `wf_child_jobs`. When workflow recovery resumes, the missing job is delivered to its parent as `workflow_child_failed`.

**Smallest fix:** Exclude jobs with an outstanding `wf_child_jobs` link from job-history deletion until the outcome has been delivered.

**Confidence:** High. WF09, WF13, delivery plan lines 301 and 348.

### 11. High — Continuation loses consumed-message deduplication

`PgWorkflowStore.cs:598–606,631–635`

A workflow consumes message `m1` and continues as new. Only unconsumed inbox rows move to the successor. A producer that lost the acknowledgment retries `m1` through the business ID, which now resolves to the successor. Its inbox contains no deduplication proof, so the message can be consumed again.

**Smallest fix:** Preserve message-ID deduplication across the continuation chain independently of pending payload transfer.

**Confidence:** High. WF25, delivery plan line 318.

### 12. High — A fork can compensate an inherited effect

`PgWorkflowStore.Control.cs:255–261,299–327`

A source run charges a customer. A fork inherits that successful charge checkpoint. The compensation query treats the copied row as an effect owned by the fork, so both runs can independently request a refund for the same payment.

**Smallest fix:** Persist inherited-effect provenance and reject compensation of inherited steps.

**Confidence:** High. WF32, delivery plan line 364 explicitly prohibits inherited compensation rights.

### 13. Medium — Fork copies waits that should require fresh execution

`PgWorkflowStore.Control.cs:262–269`

A source workflow times out waiting for approval, then reaches a later checkpoint. Forking at that checkpoint copies the timed-out approval wait. The fork immediately replays that timeout instead of establishing its own wait. The same SQL copies resolved child and sleep waits.

**Smallest fix:** Remove the wait-copy statement and inherit only the permitted step and decision records.

**Confidence:** High. Spec 24 §13.5 explicitly excludes waits.

### 14. Medium — Retention exceeds both batch budgets

`PgStore.Retention.cs:158–161,217–249`

A configured 100-row cleanup batch can expire 100 jobs and another 100 workflow runs. The workflow path also deletes all associated results, inbox payloads, attempts and history without accounting for the detail-byte limit. Large runs can repeatedly exceed the statement timeout and roll back the entire batch.

**Smallest fix:** Share the remaining row and detail-byte budgets across job and workflow expiry. Make oversized workflow detail cleanup resumable.

**Confidence:** High. WF13, spec 17 §4.1.

### 15. Medium — Recovery work grows with unrelated history

`PgWorkflowStore.cs:766–772,791–809`

The child query limits matching rows but can inspect every unfinished child when none has completed. The run sweep pages through terminal history as well as active runs. At 100 rows per second, a million historical runs can put an orphan almost three hours away from repair. Sustained creation above the sweep rate can prevent the cursor from wrapping.

**Smallest fix:** Page indexed active candidates, maintain a bounded cursor over unfinished child links, and use an indexed deadline scan. Give each sweep a fixed upper boundary.

**Confidence:** High. WF22, WF26, delivery plan line 316.

### 16. Medium — Replay and management reads materialize unbounded payloads

`PgWorkflowStore.cs:310–334`, `PgWorkflowStore.Management.cs:104–156`

Every activation loads every saved step result and every inbox payload, including consumed messages, while holding the run lock. A permitted 10,000-step run with 256 KiB results can require approximately 2.4 GiB just for results. Even a small management history request loads the full run before paging.

**Smallest fix:** Load bounded metadata and fetch required payloads on demand. Apply management paging and projections in SQL.

**Confidence:** High. WF18, WF22, WF31, WF42.

### 17. Medium — Expired results silently become valid default values

`PgStore.Retention.cs:243–246`, `PgWorkflowStore.cs:841–852`, `src/Runwick/Workflows/WorkflowClient.cs:77–78`

A workflow completes with integer result `42`. Retention clears its result, but the client-facing store read omits `detail_expired_at`. A later `WaitForResultAsync<int>` reports successful completion with `0`, creating a result the workflow never produced.

**Smallest fix:** Carry detail expiry through the client-facing run record and return an explicit `detail_expired` error when the requested result has expired.

**Confidence:** High. WF13.

## Migration and outbox

- **PostgreSQL revision 33 → 34:** No separate migration blocker found. The baseline remains unchanged, the new migration preserves job data, and the audit constraints retain the existing operations. The upgrade test covers an existing pending job. WF21 still lacks a complete rehearsal with the released v0.3.0 binary, interrupted revision-34 migration and old-reader rejection.
- **PostgreSQL outbox:** No separate implementation defect found. `src/Runwick.Outbox.Postgres` has no changes in this diff. Workflow starts use the existing generic outbox path. The current workflow outbox test covers duplicate staging, but leaves lost delivery acknowledgments and cross-destination recovery untested.
- **Ordinary park and signal transactions:** The run-row locking and staged job completion are structurally sound. I found no separate split-commit window in the normal park or wake path.

**Summary:** 17 findings, including 11 high-severity issues. The first fixes should protect transactional step commits, ownership fencing, cancelled staged starts and durable timer recovery.

This was a static review with inspection of the existing tests and installed Npgsql implementation. I did not execute the integration suite or modify any files.