# Workflow store fixes review

Reviewed `2e9ba984 → 570a00a6`, including both SQL stores, migrations, retention, the revised workflow specification and the engine integration.

**I would block release.** Both stores can report a transactional step as successful after its business writes rolled back. Recovery can still strand a workflow, and the fork implementation can create work on a queue the caller lacks permission to start on.

| Earlier findings | Complete | Partial | Missing |
|---|---:|---:|---:|
| PostgreSQL | 9 | 7 | 1 |
| SQLite | 10 | 7 | 1 |
| **Total** | **19** | **14** | **2** |

The counts assess the original findings individually. New defects are reported separately below.

File names beginning with `Pg` are relative to `src/Runwick.Postgres/Store/`, and those beginning with `Sqlite` are relative to `src/Runwick.Sqlite/Store/`. P and S refer to the numbered findings in `postgres.md` and `sqlite.md`.

## Standards and transaction safety

### 1. High — A rolled-back business transaction can report success

**P1, S2 — Partial. High confidence, reproduced in SQLite.**

`PgWorkflowStore.Steps.cs:67–86,112–116`  
`SqliteWorkflowStore.Steps.cs:49–68,73–74`  
`src/Runwick/Workflows/WorkflowContext.cs:558–563`

The new verification reads correctly wait for the original transaction to end. Both stores also reject duplicate completed checkpoints. However, the engine now saves a `pending` checkpoint before executing a compensatable step.

1. The engine saves the pending charge checkpoint.
2. The transactional body writes the payment and replaces the checkpoint with a successful result.
3. COMMIT fails because of a deferred constraint. The transaction rolls back.
4. Verification finds the earlier pending row. Both implementations interpret its existence as proof of success.
5. The handler receives the payment result and can continue without the payment.

I reproduced this using the migrated SQLite schema and a deferred foreign-key failure. The verification query returned `1`, the checkpoint remained `pending`, and the payment table was empty.

**Smallest fix:** Require a successful checkpoint matching the intended generation and try. Carry those identities into verification. Add a compensatable transactional-step test with both a rejected commit and a lost acknowledgment.

### 2. High — PostgreSQL can admit a checkpoint after lease expiry

**P2 — Partial. High confidence.**

`PgWorkflowStore.cs:142–145,265–268,403–413`

The reverse-order claim case is fixed. The remaining problem is the fence's `UPDATE ... WHERE EXISTS` predicate.

A live attempt begins a checkpoint while another transaction holds the run row with `SELECT ... FOR UPDATE`. PostgreSQL can evaluate the job lease predicate before waiting for that row. The lease expires. The other transaction releases its lock without changing the row, and the original update can proceed using the earlier successful predicate.

**Smallest fix:** Lock the run first, then check the current job attempt and lease in a fresh statement, using the store clock. Lock the job consistently with the settlement path where needed. Test a checkpoint blocked across expiry by a lock-only transaction.

### 3. High — SQLite transactional steps use a stale lease clock

**S1 — Partial. High confidence.**

`SqliteWorkflowStore.Steps.cs:26–38`  
`SqliteWorkflowStore.cs:19–23,371–381`

The ordinary claim and checkpoint paths now reject expired attempts. A caller-transaction step samples `tx.Now` before invoking user code.

A step starts shortly before lease expiry, holds `BEGIN IMMEDIATE` while running, and prevents renewal from acquiring the writer. It finishes after expiry. Its checkpoint still compares the lease against the earlier timestamp and can commit.

**Smallest fix:** Refresh the store clock immediately before fencing the transactional checkpoint. Test with a body that advances the clock past the lease while holding the writer.

### 4. Medium — Caller-owned starts still skip the initial maintenance gate

**P3, S3 — Partial. High confidence.**

`PgWorkflowStore.cs:206–244`  
`SqliteWorkflowStore.cs:171–204`

The normal workflow transactions and caller-transaction steps now check the gates. The caller-owned start paths enter `Start` directly inside their savepoints.

During maintenance, an identical staged start can read the binding and return the existing run without ever invoking the gated dispatcher. A new start also attempts the binding mutation before the creation gate.

The existing savepoint protects the new binding when dispatch refuses the operation.

**Smallest fix:** Invoke `Gate` immediately inside the savepoint, before accessing bindings. Test identical and new staged starts after maintenance begins.

### 5. Medium — SQLite busy handling remains incomplete

**S4 — Partial. High confidence.**

`SqliteWorkflowStore.cs:34–78`  
`SqliteWorkflowStore.Steps.cs:26–38`  
`SqRunner.cs:122–154,450–461,511–531`

Ordinary workflow writes now acquire a lane permit and retry busy errors. They implement a separate retry loop that ignores the remaining operation deadline, exposes raw exceptions after exhaustion and retries the entire transaction on a busy COMMIT.

A control with little time remaining can wait through multiple full busy timeouts. A park that already staged completion can encounter a busy COMMIT, roll back and attempt to stage the same completion again. The worker's staging guard then rejects it.

Caller-transaction steps also open a writer connection without acquiring the lane permit.

**Smallest fix:** Share the runner's deadline, admission and error-classification logic. Retry a busy COMMIT on the existing transaction while its budget permits. Acquire the appropriate permit before opening a transactional-step connection.

### 6. Medium — PostgreSQL session cleanup remains incomplete

**P6 — Partial. High confidence.**

`PgWorkflowStore.Steps.cs:24–28,55–65,90–105`  
`PgDataSources.cs:132–145`

The producer semaphore and release-before-verification changes are correct.

`RESET ALL` resets configuration parameters but leaves other session state, including temporary tables and session-level advisory locks. A successful body can leave these behind on a connection subsequently borrowed by another operation. The reset failure handler also assumes the connector will be discarded.

**Smallest fix:** Use connections with normal Npgsql session reset for user transactions, or implement complete session cleanup and discard connections whose cleanup fails.

### 7. High — Fork checks permission on a different queue from the one it uses

**New regression. High confidence.**

`PgWorkflowStore.Control.cs:245`  
`SqliteWorkflowStore.Control.cs:244`  
`src/Runwick/Management/ManagementSession.Workflows.cs:39–46,924–929`

A caller has Read and Fork on queue A and Start only on queue B. The request runs on a host whose activation queue is B. Management authorizes B, but both stores overwrite the destination with `Queue = run.Queue`, which is A.

The caller creates a new run on A without Start permission there. This contradicts spec 24 §17.1.

**Smallest fix:** Preserve the authorized `a.NewRun.Queue` when constructing the fork. Add a successful cross-queue fork test that checks the stored destination as well as the permission decision.

## Spec and recovery correctness

### 8. High — Recovery can permanently skip a lost timer

**P7, S7 — Partial. High confidence, reproduced in SQLite.**

`PgWorkflowStore.cs:966–995`  
`SqliteWorkflowStore.cs:905–934`  
`src/Runwick.Postgres/Sql/0002_workflows.sql:206`  
`src/Runwick.Sqlite/Sql/0005_workflows.sql:194`

The timer association and ordinary repair are implemented. The recovery cursor contains only `(due_at, run_id)`. A group and its members share both values.

I reproduced the production page size of 100 using 99 earlier overdue waits and a group containing one member. The member occupied slot 100. The group timer fell beyond that page.

| Recovery pass | Rows returned | Target group timer examined |
|---|---:|---|
| 1 | 100 | No |
| 2 | 0 | No |
| 3 | 100 | No |
| 4 | 0 | No |

The strict cursor comparison skips the remaining tied row every time. The group can remain waiting indefinitely.

**Smallest fix:** Exclude members before applying the limit. Add `wait_id` to the index, ordering and cursor so parallel waits with the same due time are also distinguishable.

### 9. High — A fork can repeat a pending effect and then refuse its compensation

**New regression. High confidence.**

`PgWorkflowStore.Control.cs:256–262,399–457`  
`SqliteWorkflowStore.Control.cs:255–261,390–447`  
`src/Runwick/Workflows/WorkflowContext.cs:450–465,539`

The fork copies every earlier step, including newly supported `pending` rows.

A charge starts in parallel with another step. The charge is pending when the later step completes. An operator forks at the later step. The pending charge is copied with inherited provenance.

The fork executes the pending charge with its own idempotency key. Its successful checkpoint retains `inherited_from`, so subsequent compensation is refused even though the fork performed the effect.

**Smallest fix:** Refuse a fork whose inherited prefix contains pending work. Include the blocker in preview and test a pending parallel effect.

### 10. High — A deadline can retire compensation waits belonging to a completed run

**New regression. High confidence.**

`PgWorkflowStore.cs:297–303,618–619`  
`SqliteWorkflowStore.cs:258–264,576–577`  
`src/Runwick/Workflows/WorkflowActivationHandler.cs:100–125`

Recovery and explicit abandonment correctly exempt compensation of a terminal run from its former deadline. Claim does not apply the same exemption.

A completed run enters compensation before its original deadline. Its undo parks on two waits. One timer wakes it after the old deadline. Claim latches `timed_out` and retires the other open wait. Compensation still runs first, but the retired wait can now replay as already closed or fail to make progress.

**Smallest fix:** Apply `!Closed(row)` to the claim's deadline latch, consistently with recovery. Test compensation of a completed run across its former deadline.

### 11. Medium — Fork bindings use the obsolete start fingerprint

**New regression. High confidence.**

`PgWorkflowStore.Control.cs:245`  
`SqliteWorkflowStore.Control.cs:244`  
`src/Runwick/Workflows/WorkflowDefinition.cs:200–203,318–320`

Normal starts now fingerprint input, version, queue and timeout. Fork still stores an input-only digest.

After a fork creates a business binding, an otherwise identical client start using that business ID calculates a different digest and receives `workflow_start_conflict`.

**Smallest fix:** Compute `StartDigest` using the fork's actual input, pinned version, authorized queue and effective timeout.

### 12. Medium — Recovery still has unbounded scans and starvation cases

**P15, S16 — Partial. High confidence.**

`PgWorkflowStore.cs:887–894,917–936,968–980`  
`SqliteWorkflowStore.cs:827–835,857–875,907–919`

The new active-run and child-link indexes improve the original scans. I confirmed SQLite uses indexed range searches for both.

Three issues remain.

- SQLite's optional timer cursor makes it scan earlier due entries again. With a one-row page, I measured 134 SQLite VM instructions near the beginning, 50,032 around entry 5,000 and 100,032 around entry 10,000.
- PostgreSQL uses volatile `clock_timestamp()` as the upper bound for deadline and timer candidate scans. This prevents a stable index range bound and can require inspecting future entries when nothing is due.
- The active-run and child cursors still have no fixed end for a sweep. With sustained creation of increasing UUIDv7 IDs faster than the scan rate, a previously scanned child that subsequently finishes can wait indefinitely for wraparound.

**Smallest fix:** Use separate first-page and subsequent-page queries with indexed tuple comparisons. Use a fixed timestamp for candidate selection and recheck under lock. Capture the maximum key at the beginning of each sweep.

### 13. Medium — Workflow retention still cannot process oversized histories incrementally

**P14, S6 — Partial. High confidence.**

`PgStore.Retention.cs:209–220,251–287`  
`SqliteStore.Retention.cs:175–185,210–250`

The shared root-row budget and remaining byte calculation are correct for ordinary batches. The revised spec explicitly allows at least one item per batch.

The exceptional item can nevertheless contain gigabytes of step results. Both implementations delete its entire history in one transaction. Superseded records and wait results can add substantial work beyond the measured byte count.

An oversized oldest run can repeatedly time out in PostgreSQL or monopolize SQLite's writer. The code comments explicitly defer splitting such records.

**Smallest fix:** Mark oversized runs as expiring and delete their detail in resumable bounded chunks. Keep their detail unavailable to controls and replay during that transition.

### 14. Medium — Replay and management reads still load entire histories

**P16, S17 — Missing. High confidence.**

`PgWorkflowStore.cs:357–385`  
`PgWorkflowStore.Management.cs:104–156`  
`SqliteWorkflowStore.cs:317–342`  
`SqliteWorkflowStore.Management.cs:102–151`

Claims still materialize every step result, wait result and inbox payload, including consumed messages. Management detail reads still load these values before application-side paging.

At the documented limits, step results alone can approach 2.44 GiB. SQLite performs the claim load under its only writer lock.

**Smallest fix:** Page management projections in SQL and fetch replay payloads on demand, or enforce an aggregate history budget. The acknowledged claim-load deferral is accurate. The management-read problem remains as well.

## Earlier findings correctly fixed

All entries below have high confidence from source inspection unless execution is specified. No further implementation change is required for the original scenario.

| Finding | Original severity | Evidence and verdict |
|---|---|---|
| P4 | High | `PgWorkflowStore.cs:206–220` now rolls back the start savepoint with `CancellationToken.None`. Caller cancellation no longer skips rollback. |
| P5 | High | `PgWorkflowStore.cs:119–136,184–195,748–773` samples decision time after the run lock and uses it for signal cutoffs. Staged starts calculate their deadlines from the current store clock. |
| P8, S8 | High | `PgWorkflowStore.cs:297–327,514–518` and `SqliteWorkflowStore.cs:258–288,481–485` latch overdue ordinary claims and prevent overdue parks from dispatching children. |
| P9, S12 | High | `PgWorkflowStore.cs:941–962` and `SqliteWorkflowStore.cs:880–901` repair orphaned compensation based on actual execution state. |
| P10, S14 | High | `PgStore.Retention.cs:377–382` and `SqliteStore.Retention.cs:346–351` preserve jobs with undelivered child links. Recovery also rechecks the outcome in its delivering transaction. |
| P11, S9 | High | `PgWorkflowStore.cs:726–735` and `SqliteWorkflowStore.cs:681–689` check message IDs across the continuation chain. Retention protects predecessor inboxes while successor detail remains. |
| P12, S10 | High | `PgWorkflowStore.Control.cs:258–262,313–316` and `SqliteWorkflowStore.Control.cs:257–261,311–314` retain inherited provenance and reject compensation of inherited successful effects. See finding 9 for the new pending case. |
| P13, S18 | Medium | `PgWorkflowStore.Control.cs:253–264` and `SqliteWorkflowStore.Control.cs:252–263` no longer copy waits. A fork establishes fresh waits. |
| P17 | Medium | `PgWorkflowStore.cs:1002–1013` and `src/Runwick/Workflows/WorkflowClient.cs:73–79` propagate expiry and throw `detail_expired` for a completed run whose result was removed. SQLite also carries expiry. |
| S5 | Medium | `0005_workflows.sql:228–236` preserves the old audit sequence. Confirmed by executing all migrations with three, one and zero surviving audit rows. The next ID was 4 in every case. |
| S11 | High | `WorkflowContext.cs:433–434,1153–1169` scopes undo steps and waits to a marker containing the target ID and generation. A rerun's new effect gets a distinct undo identity. |
| S13 | High | `SqliteWorkflowStore.cs:576–577,789–797` retires ordinary open waits when abandonment latches. An old wait cannot consume a signal intended for cleanup. |
| S15 | High | `SqliteStore.Management.cs:229–250,314–330` and `ManagementSession.cs:547,597–614` enforce workflow queue scope before audit aggregation and pagination. I also exercised the SQLite predicate against two queues. |

## Engine merge and declared deferrals

### High — Unresolved commits can still be masked by a parallel fault

**New finding. Medium confidence.**

`src/Runwick/Workflows/WorkflowContext.cs:241–245,333–340,633–637,710–713`  
`src/Runwick/Workflows/WorkflowActivationHandler.cs:222–247`

The ordinary merge is correct. `StoreOutcomeUnknownException` escapes the body retry loop and `Fault` rethrows it even on the last execution. Permanent handler failures retain their immediate settlement behavior.

The remaining edge case is `_fatal ??= ex`. If one parallel step records an ordinary store exception first and another subsequently reports an unresolved commit, the latter is discarded. On the final activation execution, the handler can settle the run as failed without resolving that commit.

**Smallest fix:** Give unresolved outcomes and ownership loss precedence over ordinary faults when collecting concurrent failures. Test both arrival orders on the final execution.

The other declared deferrals are accurately described.

| Deferred finding | Status and remaining consequence |
|---|---|
| Engine 7 — Medium | `WorkflowTelemetry.cs:49–55` still infers wait identity from timestamp equality. Simultaneous resolutions can double-count. Paused wakes can be omitted. Return explicit resolved wait IDs. |
| Edges 7 — Medium | `WorkflowContext.cs:122–145,464,695–700` preserves parked-retry dependencies, but fresh calls after crash replay still derive dependencies from the delivery frontier. Persist the original dependencies where needed. |
| Management signal — High | `ManagementSession.Workflows.cs:815–873` validates separately from delivery. A replacement wait can receive the earlier operator's message. Pass the expected wait ID and revision into the locked store operation. |
| Redis 14 — Medium | `RedisWorkflowStore.Management.cs:327–346,359–384` still performs separate registry and count reads without validating one consistent revision. A transition between reads can omit or double-count a run. |
| Redis 17 — Medium | `RedisWorkflowStore.Control.cs:504–550` retains the 5,000-candidate cap. A later matching candidate can disappear silently. Continue paging or return a budget error. |

## Migration and acceptance coverage

**PostgreSQL 33 → 34:** I found no separate migration blocker in `0002_workflows.sql`. The new columns, pending state and indexes are additive relative to revision 33. Editing the migration in place is consistent with the stated unreleased revision.

**SQLite 4 → 5:** The audit sequence correction works, including an empty audit table. The new recovery indexes work for the active-run and child-link scans.

Three coverage gaps remain.

- **Medium, high confidence.** `tests/Runwick.Sqlite.Tests/SqliteWorkflowTests.cs:205–233` now seeds audit history, but still does not seed the jobs and receipts its upgrade scenario is supposed to preserve. Add actual revision-4 jobs, receipts and the all-audits-deleted case.
- **Medium, high confidence.** `tests/Runwick.Postgres.Tests/MigrationTests.cs:76–114,207–249` covers interrupted phases and a pending job. The upgrade fixture temporarily changes the revision to use the current client. WF21 still needs the released binary and incompatible-old-reader rehearsal.
- **Medium, high confidence.** `tests/Runwick.Outbox.Tests/WorkflowOutboxTests.cs:22–49` still exercises duplicate staging from both SQL sources against PostgreSQL. WF12 needs lost delivery acknowledgments and cross-destination redelivery coverage.

## Verification

I inspected the complete requested diff and surrounding implementations. I executed the SQLite migrations and targeted SQL reproductions in memory using SQLite 3.45.1, including audit sequence preservation, deferred commit failure, recovery pagination, query plans and audit filtering.

I did not run the .NET integration suite or a live PostgreSQL concurrency test. PostgreSQL locking findings are based on static review. No files were edited.

**Release priorities:** Fix commit verification first, then the ownership fences, fork authorization and pending-effect inheritance, followed by timer recovery and compensation deadlines.