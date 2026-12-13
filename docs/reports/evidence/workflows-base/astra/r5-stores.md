# Round 5 review — signals and stores

**Verdict — YES. Proceed to P0–P3.** Both round 4 handoff blockers are fixed. I found no new defect in the assigned area that warrants holding the base.

Reviewed `04325205 → 02f022a5` against `r4-stores.md` and the revised workflow specification.

## Blocker disposition

| Round 4 blocker | Severity | Status | Confidence |
|---|---|---|---|
| 1. Signal validation can deadlock the SQLite writer | High | **Fixed** | High |
| 4. A removed refund can produce a durable `undone` marker | High | **Fixed** | High |

### 1. Signal transaction deadlock

`ManagementSession.Workflows.cs:962–976`  
`PgWorkflowStore.cs:25–45,855`  
`SqliteWorkflowStore.cs:48–63,115–120,861`  
`RedisWorkflowStore.cs:208–225,1244–1250`

When the store encounters a payload type the session has not checked, the attempt exits without inserting the message. PostgreSQL and SQLite release their transactions and admission permits. Redis exits before committing.

The session then deserializes the payload. A constructor can perform another write through the same store. The next attempt repeats duplicate detection, wait selection and contract validation.

I verified that changing the selected type between attempts rejects an incompatible payload and that a competing duplicate takes precedence.

**Smallest fix:** None remaining for this blocker.

### 2. Removed refund and compensation history

`WorkflowContext.cs:115–120,1121–1123,1581–1606`  
`WorkflowActivationHandler.cs:151–155`  
`PgWorkflowStore.Control.cs:505–529`  
`SqliteWorkflowStore.Control.cs:491–513`  
`RedisWorkflowStore.Control.cs:507–524`

A refund parks for retry. Its timer resolves. Replacement compensation code returns without calling the refund.

The new check finds the target's unvisited retry after draining outstanding work. It reports `workflow_replay_mismatch` before saving `undone`. The stores record failed compensation, leaving the target available for another request.

The regression covers both open and timer-resolved retries, plus an unchanged refund that completes successfully.

**Smallest fix:** None remaining for this blocker.

## Spec and recovery correctness

The other round 5 changes also passed their targeted checks.

| Change | Evidence | Assessment |
|---|---|---|
| Result handovers | `WorkflowContext.cs:164–181,628–648` | **Fixed.** Removing an approval prevents shipping in either call order. |
| Drain ordering | `WorkflowContext.cs:365–371` | **Fixed.** A resolution completing during the drain cannot hide its queued delivery through the previous check ordering. |
| Retries without owner digests | `WorkflowContext.cs:115–120,1121–1123` | **Fixed.** Legacy retries participate in replay checks across phases, as specified. |
| Unknown signal types | `ManagementSession.Workflows.cs:905–916,968–984` | **Fixed.** An unloaded declared type produces `workflow_signal_type_mismatch` without insertion. |

High confidence for these sequences. No additional blocking fix identified.

## Standards

### 1. Low — The signal regression does not exercise a changing contract

`tests/Runwick.Harness/Workflows/WorkflowManagementTests.cs:821–828`

The constructor sends a signal to `side`, leaving the selected `go` wait unchanged. The test establishes SQL reentrancy but would miss a future regression that reused a validation result after another sender changed the wait.

**Smallest fix:** Add a constructor hook that resolves `go` and opens an integer wait at the same address. Assert that the outer incompatible payload is rejected and only the competing message is stored.

**Confidence:** High. This is a coverage gap. The current implementation passed an independent changing-contract probe.

### 2. Low — Contract discovery uses two error channels

`ManagementSession.Workflows.cs:965–975`

A cache miss communicates through both a string exception code and an assignment to the captured `unbound` variable. Future changes could separate those two conditions.

**Smallest fix:** Use a private exception carrying the requested type name.

**Confidence:** High. Maintainability judgment.

## Known gaps for Sol and the 24-hour soak

Retain the following previously reported items. None changed the handoff verdict.

| Severity | Outstanding work and smallest next check | Reference |
|---|---|---|
| High | Measure and bound Redis activation, management and purge reads with large histories and superseded results. | `r3-redis.md:141–163` |
| High | Rehearse released-binary upgrades, incompatible readers, backup and restore. Extend Redis interruption coverage. | `r3-mgmt.md:209–223` |
| Medium | Apply the Redis timer cutoff to individual waits and bound repairs within each run. | `RedisWorkflowStore.cs:1482–1508` |
| Medium | Replace child-link `HSCAN` recovery with an ordered sweep and fixed upper bound. | `RedisWorkflowStore.cs:1383–1386` |
| Medium | Exercise PostgreSQL management gate changes and handle serialization failures within the read budget. | `r3-sql.md:77–96` |
| Medium | Correct superseded-record byte accounting and remove Redis history-sizing preflight. | `r3-sql.md:97–123`, `r3-redis.md:126–140` |
| Medium | Stabilize expired previews and counts. Prevent inaccessible history from being recreated after purge. | `r3-sql.md:141–164,229–247` |
| Medium | Measure SQLite consumed-message lookup scaling and avoid repeated dependency reads. | `r3-sql.md:165–212` |
| Medium | Attribute interrupted Redis expiry counts to their actual UTC days. | `r3-redis.md:81–95` |
| Medium | Recover invalid dashboard cursors and correct management history-read measurements. | `r3-mgmt.md:145–170` |
| Medium | Complete the SQLite ordinary-job upgrade fixture, outbox combinations and WF22 replay measurements. | `r3-sql.md:283–293` |
| Low | Count type-mismatch rejections in signal telemetry. | `ManagementSession.Workflows.cs:982–988` |
| Low | Consolidate duplicated wait eligibility and SQLite ownership predicates. | `r4-stores.md`, finding 3 |

## Verification

- `git diff --check` passed.
- All four new engine regression tests passed when independently executed from prebuilt assemblies matching `02f022a5`.
- Six management signal retry probes passed against a test store, including changing contracts, unavailable types and competing duplicates.
- In-memory SQLite checks using the production SQL passed for rollback, competing delivery, stale waits, duplicate recognition and retry digest preservation.
- Existing round 5 logs show 87 core and 52 Redis workflow tests passing. The initial SQLite and PostgreSQL runs reported three timer-related failures in total. All three passed on each of three targeted reruns.

I did not independently rerun the full provider integration suites. Retain the timer failures for soak monitoring.

No files were edited.

**Final recommendation — Proceed to P0–P3.** Both assigned handoff blockers are closed. Carry the remaining qualification work into Sol's adversarial pass and the 24-hour soak.