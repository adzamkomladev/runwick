# Round 3 SQL workflow store review

Reviewed `779498f9 → 7b85e410` against `final-sql.md` and the updated workflow, retention and provider specifications.

**Verdict — No. Hold the base for two correctness blockers.** Expired-run reactivation is fixed, but wait-bound signals can still reach a different wait, and transactional commit verification can still succeed after lease expiry.

| Previous SQL findings | Count |
|---|---:|
| Fixed | 7 |
| Partial | 6 |
| Missing | 0 |

File references beginning with `Pg` are relative to `src/Runwick.Postgres/Store/`, and those beginning with `Sqlite` are relative to `src/Runwick.Sqlite/Store/`.

## Standards

### 1. High — A bound signal can still answer a different wait

**Release blocker. High confidence. Reproduced with SQLite SQL.**

- `PgWorkflowStore.cs:823–874`
- `SqliteWorkflowStore.cs:825–869`
- `src/Runwick/Workflows/WorkflowContext.cs:1092–1094,1129–1137`
- Spec 24 §§7.3, 17.4

The locked validation correctly checks the named wait, its address, its cutoff and the supplied revision. The binding is lost when the run is already `ready` or `running`.

1. A run parks with an event read and a parallel step's delayed retry.
2. The operator pauses it. The retry timer fires, leaving the run `ready` and the event read open.
3. Two callers send different message IDs targeting that same event wait and current revision.
4. Both stores accept both messages. Neither resolves the named wait, records its intended recipient, nor advances the revision.
5. On resume, replay takes the first message. The second can satisfy a subsequent read at that address.

My SQLite reproduction produced these results.

| Operation | Run state | Revision | Named wait matches |
|---|---|---:|---:|
| First signal | ready | 12 | 1 |
| Second signal | ready | 12 | 1 |

The wait remained open. Both inbox rows had `consumed_by_wait = NULL`.

**Smallest fix:** Refuse a bound signal before insertion when the store cannot atomically reserve or resolve its named wait. If bound signals must remain available during ready and running states, persist a reservation for that wait and enforce it during replay. Add a two-sender regression test using the paused retry sequence.

### 2. High — Commit verification still accepts an expired owner

**Previous finding 6 — Partial. Release blocker. High confidence.**

- `PgWorkflowStore.Steps.cs:120–129`
- `SqliteWorkflowStore.Steps.cs:113–118`
- `PgWorkflowStore.cs:470–479`
- `SqliteWorkflowStore.cs:485–495`
- Spec 24 §§2.3, 15.3

Round 3 correctly prevents another activation's successful try from proving the original activation's commit. However, the verification predicate still checks only `owner_attempt` and `state = 'running'`.

1. A transactional step commits, but the worker loses the acknowledgment.
2. Verification is delayed beyond the backing job's lease.
3. No replacement activation has claimed the run yet.
4. Verification finds the previous owner and successful checkpoint.
5. The expired worker obtains its local result and can continue handler execution. If the checkpoint was absent, it could instead retry the body.

The updated specification explicitly requires verification to run under the same fence as a save.

With a running job whose lease expired at 99 and a decision time of 100, SQLite returned:

| Predicate | Matching rows |
|---|---:|
| Commit verification owner | 1 |
| Successful checkpoint | 1 |
| Live-owner value-read fence | 0 |

**Smallest fix:** Share the live-job ownership check between commit verification and value reads. PostgreSQL must check the job after acquiring the run lock. SQLite should check it under its writer lock using the current store clock. Verification should leave the revision unchanged.

Add an expiry-before-takeover test alongside the new replacement-owner tests.

### 3. Medium — PostgreSQL repeatable-read management calls can surface serialization failures

**New regression. Medium-high confidence.**

- `PgWorkflowStore.Management.cs:27–44`
- `PgWorkflowStore.cs:35–44`
- `PgRunner.cs:728–749`
- `src/Runwick/Management/ManagementSession.cs:248–265`
- Spec 04 P-13 and spec 24 §17.2

The page consistency fix is sound. Its interaction with the existing transaction gates needs attention.

A management transaction establishes a repeatable-read snapshot while another transaction is updating application controls. Its gate executes `FOR SHARE` and waits. When the update commits, PostgreSQL can raise `40001`.

The management budget is installed after the gate. The exception handling covers query cancellation and connection failures but leaves this PostgreSQL exception unmapped.

**Smallest fix:** Install the management timeout before gate acquisition. Use snapshot-compatible read gates or retry serialization failures within the management budget and map exhaustion to the existing store error contract.

**Known gap.** Confirm with a PostgreSQL concurrency test.

### 4. Medium — Superseded records still undercount decoded detail bytes

**Previous finding 9 — Partial. High confidence.**

- `PgStore.Retention.cs:320–324`
- `SqliteStore.Retention.cs:272–276`
- `SqliteWorkflowStore.Control.cs:377–391`
- Spec 17 §4.1 and spec 24 §17.6

The whole-history sizing scans are gone. The new accounting includes superseded records, but the two providers measure different quantities.

- PostgreSQL uses `pg_column_size(data)`, which can return compressed storage size.
- SQLite uses `length(data)` on JSON text, which counts characters.

I exercised SQLite's actual supersession projection with a multibyte key and a serialized result.

| Measurement | Quantity |
|---|---:|
| Charged by purge | 65,335 |
| UTF-8 bytes | 65,635 |

With a 64 KiB budget and a small preceding deletion, this record can pass the budget check despite exceeding the remaining bytes.

**Smallest fix:** Charge `octet_length(data)` on SQLite and the decoded JSON byte length on PostgreSQL. Consider recording the decoded size when superseding to avoid decoding large JSON during cleanup.

**Known gap.**

### 5. Low — Retry and signal eligibility logic remain duplicated

**Judgment call. High confidence.**

- `SqliteWorkflowStore.cs:44–70`
- `SqliteWorkflowStore.Steps.cs:90–106`
- `PgWorkflowStore.cs:823–827,862–868`
- `SqliteWorkflowStore.cs:825–829,857–863`

The SQLite BEGIN paths now share the retry count and backoff calculation. They still maintain separate exhaustion and deadline decisions. The signal paths also repeat the eligible-wait predicate between validation and delivery.

A subsequent change to one copy can recreate a provider or execution-path discrepancy.

**Smallest fix:** Share the retry decision helper and select an eligible named wait once inside the transaction, retaining its identity and group information for delivery.

## Spec and recovery correctness

### 6. Medium — Expired previews depend on how much cleanup has deleted

**Previous finding 1 — Partial. High confidence.**

- `PgWorkflowStore.Control.cs:85–88,410–425,488–499`
- `SqliteWorkflowStore.Control.cs:79–83,399–414,475–485`
- `src/Runwick/Management/ManagementSession.Workflows.cs:145,726–729`

The original data-loss defect is fixed. Both command paths refuse rerun, fork and compensation under the store lock. Receipt replay remains ahead of that decision.

The preview contract is incomplete.

1. Cleanup marks a run expired.
2. A rerun preview against a surviving step includes `detail_expired` alongside information derived from surviving records.
3. Cleanup deletes the selected step.
4. The same preview now returns `step_not_found`, because planning returns before testing expiry.
5. Compensation preview throws 410 through `RunAsync` instead of returning the specified blocker.

The new retention test checks a surviving step only.

**Smallest fix:** Return an empty preview containing `detail_expired` immediately after reading an expired head, before selecting steps or waits. Apply the same rule to compensation preview.

**Known gap.** The destructive commands themselves are protected.

### 7. Medium — SQLite consumed-message replay remains quadratic on a fresh store

**Previous finding 11 — Partial. High confidence. Reproduced on the bundled SQLite library.**

- `SqliteWorkflowStore.cs:407–416`
- `src/Runwick.Sqlite/Sql/0005_workflows.sql:206–207`
- `PgWorkflowStore.cs:396–404`
- `src/Runwick.Postgres/Sql/0002_workflows.sql:221–222`

Both migrations add the requested consumed-message index. SQLite's planner still chooses the primary key for the production lookup on a newly migrated database.

Using SQLite 3.53.3 from the project's SQLitePCLRaw package, I measured one consumed-payload lookup.

| Inbox records | Current query VM instructions | Using consumed index |
|---:|---:|---:|
| 100 | 431 | 28 |
| 1,000 | 4,013 | 22 |
| 10,000 | 40,013 | 22 |

The ordinary query reported `USING PRIMARY KEY (run_id=?)`. Running `ANALYZE` changed the plan to use the new index, but I found no corresponding initialization in the SQLite provider.

**Smallest fix:** Use `INDEXED BY runwick_wf_inbox_consumed` for this SQLite lookup, or resolve through the saved message ID and existing unique index. Add a fresh-database plan test that requires both lookup columns.

PostgreSQL has the appropriate index. Its actual plan remains unverified.

**Known gap for WF22 and the soak.**

### 8. Medium — Steps pages and expired detail still read unnecessary records

**Previous findings 4 and 12 — Partial. High confidence.**

- `PgWorkflowStore.Management.cs:124–166,196–199`
- `SqliteWorkflowStore.Management.cs:122–125,167–207`
- `src/Runwick/Management/ManagementSession.Workflows.cs:336–353`

The new indexes and separate cursor predicates work. SQLite used the requested indexes for first and subsequent pages without a temporary sort.

Two costs remain.

- Every steps page queries every step ID and every wait dependency. Paging through a long history repeats that work.
- Metadata-only detail omits payloads, inbox, history and activations, but still loads all attempts, waits and superseded metadata. During cleanup, the public detail response reports shrinking step and attempt counts.

Signal validation also loads this complete metadata projection to find a wait contract.

**Smallest fix:** Return head and attributes only after observing expiry. Resolve dependencies reachable from the requested page, and use a targeted wait-contract query for signal validation.

**Known gap.**

### 9. Medium — Management can reject a duplicate before SQL deduplication

**Atomic signal binding — Partial. High confidence.**

- `src/Runwick/Management/ManagementSession.Workflows.cs:906–925,958–967`
- `PgWorkflowStore.cs:805–820`
- `SqliteWorkflowStore.cs:808–822`

The SQL stores correctly check stored message IDs before checking whether the run is closed. Management performs payload validation first.

An operator sends a string message and loses the acknowledgment. The workflow consumes it and opens another wait at the same address expecting an integer. Retrying the original unbound request now fails type validation with 400 before reaching the store's duplicate check.

**Smallest fix:** Make duplicate detection precede payload-contract validation in the authoritative signal decision. Preserve the existing permission checks and the locked duplicate check.

**Known gap.** This produces an incorrect acknowledgment without applying the effect twice.

### 10. Medium — Edit-and-rerun can recreate history after purge

**Additional retention gap. High confidence.**

- `PgWorkflowStore.Control.cs:279–290,354–364`
- `SqliteWorkflowStore.Control.cs:278–289,352–362`
- `PgStore.Retention.cs:253,335–337`
- `SqliteStore.Retention.cs:210,283–285`

Edit-and-rerun legitimately creates an independent run from replacement input. It remains available on an expired source.

Once the source's physical purge finishes, that command writes a new history row against the expired source. The source no longer qualifies for initial expiry or marked-run cleanup.

I reproduced this with the SQLite history insertion and cleanup predicates. One history row remained, with zero eligible runs for cleanup.

**Smallest fix:** Requeue the expired source for physical purge when writing new workflow history against it, or define the post-expiry command record as audit-only. Preserve the receipt and management audit.

**Known gap.** This is a retention leak, separate from the previously fixed reactivation defect.

## Previous finding disposition

The following covers all thirteen numbered findings in `final-sql.md`. Fixed entries have high confidence from source inspection and the SQL checks described below.

| # | Severity | Status | Evidence |
|---|---|---|---|
| 1 | High | Partial | Reactivation and active-run deletion fixed. Expiry previews remain inconsistent. See finding 6. |
| 2 | Medium | Fixed | `PgWorkflowStore.Management.cs:27–35` uses repeatable read for head and page. The new gate interaction is finding 3. |
| 3 | Medium | Fixed | `SqRunner.cs:17–25`, `SqliteWorkflowStore.cs:44–70`, `SqliteWorkflowStore.Steps.cs:49–53,90–106` share BEGIN retry policy and classify exhausted busy COMMIT as known rollback. |
| 4 | Medium | Partial | Both page indexes and cursor predicates work. Full dependency reads remain. See finding 8. |
| 5 | High | Fixed | `PgWorkflowStore.cs:388–394`, `SqliteWorkflowStore.cs:396–405` check the backing job's current attempt and live lease. |
| 6 | High | Partial | Replacement-owner verification fixed. Expiry before takeover remains. See finding 2. |
| 7 | Medium | Fixed | `SqliteWorkflowStore.Steps.cs:41–44` serializes before sampling the checkpoint clock. |
| 8 | Medium | Fixed | `WorkflowContext.cs:693,714–724,770–776,1463` requires successful step and child-workflow values. Legitimately absent values remain permitted. |
| 9 | Medium | Partial | Whole-history sizing removed. Superseded byte accounting remains inaccurate. See finding 4. |
| 10 | Medium | Fixed | `PgWorkflowStore.cs:1093–1112`, `SqliteWorkflowStore.cs:1075–1094` preserve the sweep's initial due-time bound. |
| 11 | Medium | Partial | Both indexes exist. SQLite's fresh-store plan still scans the run's inbox. See finding 7. |
| 12 | Medium | Partial | Metadata projection implemented. Residual detail and unnecessary metadata reads remain. See finding 8. |
| 13 | Medium | Fixed | `PgWorkflowStore.cs:325–337`, `SqliteWorkflowStore.cs:335–349` persist the paused timer's wait ID for the next fresh claim. |

The fourteen older `re-sql.md` findings now stand at **11 fixed, 3 partial, 0 missing**. Items 1, 13 and 14 retain the verification, retention and read-scaling qualifications above.

## Other round 3 checks

| Area | Assessment |
|---|---|
| `RetirePendingAsync` | **Fixed.** `PgWorkflowStore.cs:514–520`, `SqliteWorkflowStore.cs:509–514` fence the deletion and restrict it to pending rows. `WorkflowContext.cs:859–865,905–921` distinguishes newly saved markers from earlier possible effects. |
| Drain and HandlerPump | **No SQL-store regression found.** `WorkflowContext.cs:257–275,340–356` drains tracked handovers and repeats the barrier check. `HandlerPump.cs:18–36,120–125` uses interlocked counters. Full scheduling qualification belongs to the engine review. |
| Cut dependency list | **Implemented.** `WorkflowContext.cs:147–149,186–205,586–606` distinguishes 17 from 16 entries. Both SQL providers preserve the comma-separated list without imposing a sixteen-entry storage limit. |
| Forever retention | **Fixed.** `PgStore.Retention.cs:156–163`, `SqliteStore.Retention.cs:122–127` continue processing previously marked runs after the policy changes. |
| Parallel fault precedence | **Remains fixed.** `WorkflowContext.cs:407–423` gives unresolved outcomes and ownership loss precedence over ordinary faults. |
| Reordered saved operations | **Previous rejection stands.** Spec 24 §2.4 permits reordered replay when no saved operation is skipped. |

The Redis purge scan, existence check, daily expiry counts and lexical-range helper are outside this SQL assignment.

## Remaining qualification gaps

| Severity | Item | Disposition and smallest next check |
|---|---|---|
| Medium | Approximate crash dependencies | **Partial.** `WorkflowContext.cs:147–179`. Replay can add a sibling dependency. Exercise unchanged parallel handlers across crashes. |
| Medium | Frontier and read-ahead CPU | **Partial.** `WorkflowContext.cs:165–172,783–790`. Repeated collection scans remain. Measure 10,000-step histories during WF22. |
| Medium | SQLite revision-4 ordinary job fixture | **Missing.** `SqliteWorkflowTests.cs:396–431` still seeds receipts and audits without an ordinary job. Include a pending job, generation and payload. |
| High | Released-binary upgrade rehearsal | **Missing.** `MigrationTests.cs:207–249` uses reconstructed revision-33 state. Run the actual released binary, upgrade, incompatible-reader and restore rehearsal before release. |
| Medium | Redis interruption coverage | **Partial.** `RedisWorkflowTests.cs:571–624,751–890` adds retention cases. Broader transition interruption coverage remains a separate provider qualification task. |
| Medium | Workflow outbox coverage | **Partial.** `WorkflowOutboxTests.cs:22–49` still exercises duplicate staging against PostgreSQL. Add lost acknowledgments and all six source/destination combinations. |

## Verification

I inspected the complete requested SQL-provider diff, associated engine and management paths, migrations, tests and specifications.

I ran in-memory SQLite checks using versions 3.45.1 and 3.53.3, including the project's bundled native library. These covered signal interleaving, expired-owner verification, live-job predicates, pending marker deletion, tied timer pagination, paging plans, consumed-message query costs, superseded record sizes and post-expiry history.

The timer check reached the 101st tied wait on page two and excluded a newly due timer. The active-run purge predicates excluded ready and compensating runs.

PostgreSQL findings are based on source inspection. No local PostgreSQL server was responding. I did not run the .NET integration suite. No files were edited.

## Final verdict

**Do not advance `7b85e410` to P0–P3 yet.**

Only two items warrant holding the base:

1. **Preserve the named signal binding through delivery**, including ready and running states.
2. **Apply the live-job lease fence to ambiguous commit verification**, including expiry before takeover.

The remaining items can be tracked for Sol's adversarial pass, WF21/WF22 qualification and the 24-hour soak.

**Review summary:** Standards — five findings, highest severity High. Spec and recovery — five additional findings, highest severity Medium.