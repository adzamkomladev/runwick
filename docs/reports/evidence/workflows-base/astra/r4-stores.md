# Round 4 review — signals and stores

**Verdict — NO. Hold `04325205` before P0–P3.**

All four distinct round 3 blockers in the assigned area are fixed. Two remaining defects warrant a hold. One can deadlock the SQLite writer. The other can permanently record a compensation as successful without completing its refund.

I reviewed `7b85e410 → 04325205` against the three round 3 reports and the revised workflow specification.

## Round 3 blocker disposition

All entries have high confidence.

| Previous blocker | Severity | Status | Evidence |
|---|---|---|---|
| SQL 1, Redis B1, management 1 — bound signal reaches another wait | High | **Fixed** | `PgWorkflowStore.cs:827–878`, `SqliteWorkflowStore.cs:833–877`, `RedisWorkflowStore.cs:1231–1261`. Two senders targeting an open wait while the run is ready now receive `stale_wait`. Neither message enters the inbox. |
| SQL 2 — expired owner verifies an ambiguous commit | High | **Fixed** | `PgWorkflowStore.Steps.cs:121–125`, `PgWorkflowStore.cs:477–485`, `SqliteWorkflowStore.Steps.cs:114–118`, `SqliteWorkflowStore.cs:115–120,484–488`. Verification after lease expiry fails even before another attempt takes ownership. Neither verification advances the revision. |
| Redis B2 — recovery never returns to older runs | High | **Fixed** | `RedisWorkflowStore.cs:1425–1434,1482–1489`. The highest active run and timer cutoff survive successive pages. Continuously arriving newer runs and newly due timers no longer extend those scans indefinitely. |
| Management 2 — duplicate recognition and payload validation disagree | High | **Fixed** | `ManagementSession.Workflows.cs:949–965` and the three signal implementations above. A string-message resend after an integer wait opens returns `duplicate`. A competing delivery forces the store to select and check the current wait. |

The shared regression tests at `WorkflowManagementTests.cs:707,759`, the provider lease-expiry tests and `RedisWorkflowTests.cs:639,693` cover the original sequences. No further change is needed for those specific failures.

## Standards

### 1. High — Signal validation can deadlock the SQLite writer

**New regression. Handoff blocker. High confidence.**

- `src/Runwick/Management/ManagementSession.Workflows.cs:909–910,957–958`
- `src/Runwick.Sqlite/Store/SqliteWorkflowStore.cs:115–120,861`
- `src/Runwick.Sqlite/Store/SqExecutor.cs:155–181`
- `src/Runwick.Postgres/Store/PgWorkflowStore.cs:803,855`
- `docs/spec/03-storage-protocol.md:189`

The new `accepts` callback runs `JsonSerializer.Deserialize` while the SQL transaction holds its lock. Deserialization can execute application code through a payload constructor or property setter.

1. An operator sends a signal whose declared payload type has such a constructor.
2. SQLite begins the signal transaction on its sole writer thread.
3. The constructor synchronously waits for another write through the same store.
4. That write queues behind the signal transaction.
5. The writer cannot finish either operation. Other workflow writes, including lease renewals, also stop.

PostgreSQL has the same circular dependency when the nested operation needs the locked run.

Storage protocol §1 explicitly prohibits holding a transaction or row lock across payload decoding.

**Smallest fix:** Have the store identify the required contract after deduplication. If its validation result is unavailable, exit without writing, deserialize outside the transaction and retry. Inside the authoritative transaction, use the cached result only for the exact contract selected there. Repeat if the contract changed.

Add a regression using a payload constructor that re-enters the store, with a bounded test timeout.

### 2. Low — Payload rejection bypasses signal telemetry

**Newly exposed gap. High confidence.**

`ManagementSession.Workflows.cs:963–970`  
`WorkflowTelemetry.cs:119–129`

A rejected payload now reaches the store, but the dedicated exception handler translates it to HTTP 400 before `SignalRejected()` runs. The signal decision counter misses that rejection.

**Smallest fix:** Record the rejection in the type-mismatch handler before translating the exception.

### 3. Low — Eligibility and ownership predicates remain duplicated

**Maintainability judgment. High confidence.**

`PgWorkflowStore.cs:827,848`, `SqliteWorkflowStore.cs:833,854`, `RedisWorkflowStore.cs:1231,1242`, `SqliteWorkflowStore.cs:484–497`.

Bound-wait validation still repeats the eligibility test used for delivery. SQLite also repeats the live-owner predicate between verification and saves. A later change to only one copy can reopen the disagreement.

**Smallest fix:** Select the eligible wait once and reject a missing named match. Share SQLite's ownership predicate between both statements.

## Spec and recovery correctness

### 4. High — A removed refund can still produce a durable `undone` marker

**Incomplete round 4 retry fix. Handoff blocker. High confidence.**

- `src/Runwick/Workflows/WorkflowContext.cs:114–119,227–232,1559–1569`
- `src/Runwick.Postgres/Store/PgWorkflowStore.Control.cs:313–334`
- `src/Runwick.Sqlite/Store/SqliteWorkflowStore.Control.cs:311–332`
- `src/Runwick.Redis/Store/RedisWorkflowStore.Control.cs:334–354`
- Spec 24 §§2.4 and 13.5

The stores correctly preserve the new retry owner digest. The engine includes matching retries in `_unvisited`, but an undo that returns without starting another step can bypass the replay check.

1. An operator requests compensation of a successful charge.
2. Its refund step requests a delayed retry. The store saves the attempt and retry digest.
3. The timer resolves the retry.
4. A deployment removes the refund call. The compensation callback now returns successfully.
5. No new step admission calls `Overdue()`. `QuiesceAsync` finds no outstanding work.
6. `UndoAsync` saves `undone`. `Unfinished()` explicitly skips undo contexts.
7. The store records completed compensation. A subsequent compensation request receives `workflow_step_compensated`.

The refund never completed, but durable history says the charge was undone.

The new cleanup regression covers a renamed step. The new undo regression covers a posted refund. Neither covers a removed refund followed by an immediate return.

**Smallest fix:** After quiescence and before saving each `undone` marker, check the current target's unvisited retry history. On mismatch, fail compensation with `workflow_replay_mismatch` and leave the marker absent. Add a regression for both open and timer-resolved retries.

### 5. Medium — Redis applies the fixed timer cutoff only to the run index

**Partial implementation. High confidence.**

`RedisWorkflowStore.cs:1482–1508`  
`docs/spec/24-workflows.md:233`

A run qualifies for the current sweep through its earliest overdue wait. A second wait on that run becomes due after the sweep began. The repair transaction selects every wait satisfying `w.DueAt <= wx.Now`, so it can repair both in the same pass, even with a page size of one.

The original starvation defect is fixed. The per-pass work bound and fixed cutoff remain incomplete.

**Smallest fix:** Apply the captured cutoff inside the repair decision and limit individual wait repairs with a stable continuation.

### 6. Medium — Redis child recovery still lacks a fixed ordered sweep

**Pre-existing gap. High confidence.**

`RedisWorkflowStore.cs:1383–1386`  
`Lua/ops/wf_read.lua:55–56`  
`docs/spec/24-workflows.md:230`

Child recovery still uses `HSCAN COUNT`. New links can enter a sweep already underway, and a returned page can exceed the requested count. The specification requires job-ID ordering and an upper bound captured at the start.

**Smallest fix:** Maintain an ordered child-link index and capture its highest member when a sweep begins.

I found no demonstrated new committed-effect loss from either Redis pagination gap.

## Known gaps for Sol and the 24-hour soak

Retain the following round 3 findings. Their original reports contain the detailed sequences and proposed fixes.

| Severity | Outstanding work | Previous reference |
|---|---|---|
| High | Bound Redis activation, management and purge read volumes. Measure large histories and superseded results. | `r3-redis.md:141–163` |
| Medium | PostgreSQL repeatable-read serialization failures during management gate changes. | `r3-sql.md:77–96` |
| Medium | Superseded-record byte accounting and Redis history-sizing preflight. | `r3-sql.md:97–123`, `r3-redis.md:126–140` |
| Medium | Expired previews, shrinking detail counts and history recreated after purge. | `r3-sql.md:141–164,229–247` |
| Medium | SQLite consumed-message lookup scaling and unnecessary dependency reads. | `r3-sql.md:165–212` |
| Medium | Redis interrupted-expiry counts across skipped UTC days. | `r3-redis.md:81–95` |
| Medium | Invalid dashboard cursor recovery and management history-read measurements. | `r3-mgmt.md:145–170` |
| High / Medium | Released-binary upgrade and restore rehearsal, SQLite ordinary-job fixture, Redis interruption coverage, outbox combinations and WF22 replay measurements. | `r3-sql.md:283–293`, `r3-mgmt.md:209–223` |

The previous duplicate-before-validation gaps are closed. The new pump drain also addresses the previously reported nested-callback ordering race on source inspection.

## Verification

- `git diff --check 7b85e410 04325205` passed.
- In-memory SQLite 3.45.1 checks using the production SQL passed for live and expired ownership, cutoff equality, wait selection, correlation matching, message consumption, duplicate lookup after a contract change and retry digest preservation.
- A separate SQLite check confirmed that a synthetic `undone` marker alone causes the compensated-target lookup to recognize the target as already compensated.
- PostgreSQL, Redis and the complete .NET integration suite were not executed. The deadlock and removed-refund findings are based on source tracing.

No files were edited.

**Final recommendation — Hold P0–P3 for findings 1 and 4.** The remaining findings can proceed to adversarial testing and qualification.

**Review summary — Standards: three findings, highest High. Spec and recovery: three findings, highest High.**