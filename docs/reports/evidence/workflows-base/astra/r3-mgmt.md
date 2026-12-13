# Round 3 review — management, access and dashboard

**Verdict: NO. Hold the base at `7b85e410`.** Two signal-handling defects remain serious enough to block the handoff to P0–P3. The other findings can move to Sol’s adversarial pass and the 24-hour soak.

I reviewed `779498f9 → 7b85e410`, the previous `final-mgmt.md`, the revised workflow specification, the assigned projects, the supporting store implementations and the regression tests.

This was a read-only source review. I did not run the test suites or modify files. Confidence is **high** unless stated otherwise. File references are relative to `src/` unless indicated.

## 1. Re-check of the final report

**Nine fixed, five partial, none missing.** The classifications below concern the original reported sequences. New defects and remaining gaps follow separately.

| Item | Severity | Status | Evidence and result |
|---|---|---|---|
| A. HTTP signal routes discard `waitId` | High | **Fixed** | `ManagementEndpoints.Workflows.cs:64–65,91–96,157–164`. Both routes forward the wait ID and revision. `tests/Runwick.AspNetCore.Tests/WorkflowApiTests.cs:100–110` checks rejection and an unchanged inbox. |
| B. Wrong member’s payload contract | High | **Partial** | `ManagementSession.Workflows.cs:906–924`. Equal event names with different correlations now select the right member. Validation still happens separately from the store decision. See blocker 2. |
| C. Dashboard signals the wrong member | High | **Fixed** | `WorkflowRun.jsx:199,249`, `components/workflow.jsx:74–86`. Clicking the second member passes its wait ID into the dialog. |
| D. Lost signal response reported as rejected | Medium | **Fixed** | `WorkflowPages.cs:320–334`. The dashboard no longer rejects the old revision before deduplication. `WorkflowPageTests.cs:320–327` covers a resend after closure. A separate unbound resend problem remains below. |
| E. Duplicated compensation keys | Low | **Fixed** | `ManagementSession.Workflows.cs:733–735`. Undo membership uses `(stepId, generation)` tuples. |
| F. Wrong activation proves ambiguous commit | High | **Fixed** | `PgWorkflowStore.Steps.cs:120–129`, `SqliteWorkflowStore.Steps.cs:113–118`. The recovery read rejects the original attempt after ownership changes. |
| G. Bulk retry preview reads complete histories | Medium | **Partial** | `ManagementSession.Workflows.cs:785–800`. Both expectations are checked, duplicate reads are shared and only two failed IDs retained. Providers still load all metadata per eligible run, with additional Redis costs described below. |
| H. Rerun admitted during expiry | High | **Partial** | `PgWorkflowStore.Control.cs:84–87`, `SqliteWorkflowStore.Control.cs:80–82`, `RedisWorkflowStore.Control.cs:116–119`. Execution is protected on all three stores. Preview and detail projection remain inconsistent. |
| I. Redis deletes retained attributes | High | **Fixed** | `RedisWorkflowStore.Management.cs:765–769`. The purge excludes `a`. The new cross-provider retention test verifies retained attributes and lookup. |
| J. Redis leaves records after purge | High | **Fixed** | `RedisWorkflowStore.Management.cs:835–905`. Empty intermediate pages follow the cursor, and every record hash is checked before removing the marker. |
| K. Generation-bound pages mix snapshots | Medium | **Fixed** | `PgWorkflowStore.Management.cs:27–35`, `RedisWorkflowStore.Management.cs:462–507`, `WorkflowPages.cs:293–304`, `WorkflowRun.jsx:73–76`. Provider pages are consistent and refused cursors append no rows. A separate dashboard recovery regression remains. |
| L. Unbounded replay read-ahead | High | **Fixed** | `WorkflowContext.cs:698–705,727–790,797–818`. Prefetched value storage has a 4 MiB budget, overlapping reads share work and concurrency is capped at four. |
| M. Dashboard and management load complete histories | Medium | **Partial** | `ManagementSession.Workflows.cs:138,339,481,728,796,908`. The SQL projections omit the main value columns and inbox. Redis still transfers some result-bearing records. |
| N. Missing history-read telemetry | Medium | **Partial** | `ManagementSession.Workflows.cs:111–127,452,505`, `WorkflowContext.cs:797–825`. The new reads emit observations, but management byte counts remain inaccurate. |

## 2. Spec — handoff blockers

### 1. High — A bound signal can still reach a later wait

`Runwick.Postgres/Store/PgWorkflowStore.cs:822–858`  
`Runwick.Sqlite/Store/SqliteWorkflowStore.cs:824–854`  
`Runwick.Redis/Store/RedisWorkflowStore.cs:1229–1249`  
`Runwick/Workflows/WorkflowContext.cs:998–1007,1092–1094,1133`

The new store check verifies that the named wait is open. If the run is `ready` or `running`, the store then buffers the message using only its event address. It loses the intended wait ID.

A concrete sequence is possible with a parked retry.

1. A workflow starts a step alongside an event wait for `approval`. The step requests a parked retry. Both waits are saved.
2. Pause the run. The retry timer fires, leaving it `ready` with the approval wait still open. PostgreSQL explicitly implements this transition at `PgWorkflowStore.cs:296–310,325–339`.
3. Send two different message IDs through the management API, both naming that approval wait and its current revision.
4. Both messages pass the binding check. Neither closes or reserves the wait because the run is `ready`.
5. Resume the run. Replay consumes the first message. A subsequent approval wait at the same address can consume the second.

The second operator approval was explicitly intended for the first wait. Spec 24 §17.4 requires that the named wait be the one resolved.

The same branch exists in `MemoryWorkflowStore.cs:669–685`.

**Smallest fix:** Atomically reserve the named wait when accepting a bound message, including while the run is ready or running. Reject a second distinct delivery for that reservation. Preserve the binding through replay. Alternatively, refuse bound submissions that the store cannot reserve safely.

Add a cross-provider regression using the paused retry sequence. Assert that the second message receives `stale_wait`, that the inbox contains one accepted message and that the next approval still waits.

**Confidence:** High from the state transitions and inbox representation. I did not execute the interleaving.

### 2. High — Payload validation and duplicate handling still use different decisions

`Runwick/Management/ManagementSession.Workflows.cs:906–924,958–967`  
`Runwick/Workflows/IWorkflowStore.cs:272–284`

The session reads the event contract and deserializes the payload before calling the store. The store receives no identity for the contract that was validated.

This causes two failures.

**Lost response**

1. An unbound management signal delivers a string to an open wait.
2. The response is lost.
3. The workflow opens an integer wait at the same address.
4. The sender repeats the identical request and message ID.
5. The session returns `workflow_signal_type_mismatch` before the store can report `duplicate`.

**Competing delivery**

1. The session validates a string against the current wait.
2. Another sender resolves it.
3. The workflow reaches an integer wait at the same address.
4. The first request enters the store without a wait ID. The store accepts the string against the new wait.
5. Replay can fail deserializing the stored value.

The lookup also includes overdue waits, although the store excludes them when selecting a delivery target.

Spec 24 §17.4 requires validation against the wait the store would resolve and duplicate recognition before other signal checks.

**Smallest fix:** Make duplicate recognition and contract selection part of the guarded signal decision. If deserialization must stay outside the transaction, return a contract identity from the read, verify it before insertion and repeat validation when it changes. Preserve ordinary early-message behavior.

**Confidence:** High. The resend sequence requires no concurrent writer.

## 3. Standards — known gaps and regressions

### 3. Medium — Expired detail still influences previews and displayed counts

`ManagementSession.Workflows.cs:145,339–353,728`  
`PgWorkflowStore.Control.cs:410–425,496–499`  
`SqliteWorkflowStore.Control.cs:399–414,482–485`  
`RedisWorkflowStore.Control.cs:416–430,498–501`

After the first cleanup batch marks a run:

- Detail still calculates step counts and active time from the remaining physical records.
- Compensation preview throws 410 instead of returning the specified blocker.
- Rerun and fork previews can return residual impact lists. Once the selected step is deleted, the previews return `step_not_found` instead of `detail_expired`.

The dashboard displays those changing counts at `WorkflowRun.jsx:183–184`.

**Smallest fix:** Short-circuit marked runs before reading their records. Return retained metadata and empty previews containing `detail_expired`. Extend `WorkflowManagementTests.cs:796–891` to check all three previews before and after the selected step disappears.

The store-side execution refusal is effective, so this no longer blocks handoff.

### 4. Medium — Redis metadata reads still transfer result values

`RedisWorkflowStore.Management.cs:531–564`  
`RedisWorkflowStore.Control.cs:105,234,400`  
`RedisWorkflowStore.cs:294,474–487,1135,1582`

Complete a run with a large result, then rerun steps with large saved values. A management metadata read fetches the run document and the superseded hash.

The document contains the completed result. Superseded records can contain serialized step results because the control path loads `Parts.All` before archiving them. The metadata reader discards those values only after transfer and decoding.

This weakens the polling and bulk-preview improvements required by spec 24 §17.2.

**Smallest fix:** Separate the run result and archived result bytes from the metadata records. Read superseded metadata only for views that need it. Add a Redis read-volume test with several generations of large results.

### 5. Medium — PostgreSQL repeatable-read management calls can surface an unhandled serialization failure

`PgWorkflowStore.Management.cs:27–44`  
`PgWorkflowStore.cs:33–44`  
`PgRunner.cs:728–749`

The new isolation level correctly protects a page’s snapshot. The transaction also takes `FOR SHARE` locks on the store and application gate rows.

Suppose a capability change updates `application_controls` while a management transaction is starting. The management transaction can establish its snapshot, wait for the updating transaction and then receive SQLSTATE `40001` when that transaction commits.

This is documented [PostgreSQL repeatable-read behavior](https://www.postgresql.org/docs/current/transaction-iso.html#XACT-REPEATABLE-READ).

`Budgeted` handles cancellation and non-PostgreSQL connection errors. It does not handle this serialization failure. The management read wrapper consequently cannot translate it into the normal unavailable response.

**Smallest fix:** Retry the whole read transaction on `40001` within the management budget. Translate exhaustion into the existing store failure response.

**Confidence:** Medium-high. The locking and exception paths are explicit. I did not run a concurrent database test.

### 6. Medium — A directly opened invalid dashboard cursor never recovers

`WorkflowPages.cs:293–304`  
`WorkflowRun.jsx:63–80`  
`ClientApp/lib.jsx:74,631`

Open a workflow URL with an expired cursor. The server correctly returns no rows and an `invalid_cursor` notice. The corrective reload exists only in the Load More callback. Polling is disabled while the URL contains a cursor.

The operator therefore sees an empty list and a notice claiming the first page is displayed.

The new helper also loses the generic validation handling previously provided by `DashboardRequest.cs:87–103`. For example, `?limit=0` now reaches the dashboard’s error handling.

**Smallest fix:** Remove a refused cursor and reset both props on initial navigation as well as Load More. Reuse the generic list helper with a configurable cursor fallback.

### 7. Medium — History-read size measurements undercount management traffic

`ManagementSession.Workflows.cs:452,505`  
`WorkflowTelemetry.cs:166–183`  
`docs/spec/18-telemetry.md:165–166`

Read a nonempty step page. Its recorded size is always zero. Read a history page and the measurement counts only `Details.Length`, which measures characters and excludes the other fields.

Large metadata reads can therefore appear almost free in the WF22 measurements.

**Smallest fix:** Define and consistently measure the encoded bytes represented by each provider projection. Add assertions for nonempty pages and multibyte text.

### 8. Medium — Redis expiry counts can still land on the wrong UTC day

`RedisWorkflowStore.Management.cs:702–705`  
`Runwick.Redis/Lua/ops/cleanup.lua:249–266`

The ordinary midnight case is fixed. The remaining problem occurs across a longer interruption.

1. The last completed cleanup summary belongs to Monday.
2. Workflow expiry commits on Tuesday, but the cleanup script is interrupted.
3. Cleanup resumes Wednesday.
4. The script combines all earlier daily fields and adds them to Monday’s summary.

If there is no previous progress day, it adds earlier counts to today instead.

**Smallest fix:** Aggregate and consume pending counts by their actual date, emitting the applicable summary for each earlier day. Extend `RedisWorkflowTests.cs:859–888` with an intervening day and missing progress.

## 4. Earlier findings and deferred work

### Nine findings from `re-mgmt.md`

| Items | Severity | Status and current evidence |
|---|---|---|
| 1. Fork destination | High | **Fixed.** `ManagementSession.Workflows.cs:39–55,1019–1023`. Destination authorization remains in place. |
| 2. Hidden children in analysis | High | **Fixed.** `ManagementSession.Workflows.cs:577–623`, `WorkflowAnalyzer.cs:196–209`. |
| 3. Replacement IDs | Medium | **Fixed.** `ManagementSession.Workflows.cs:510–514`, `ManagementSession.cs:597–619`. |
| 4. Child lookup cost | Medium | **Fixed** within the documented cap. `ManagementSession.Workflows.cs:663–693`. |
| 5. Ambiguous commit | High | **Fixed.** See F. |
| 6. Pending step before cut | High | **Fixed.** PostgreSQL `:471–473`, SQLite `:458–460`, Redis `:474–476` in their respective workflow control files. |
| 7. Bulk preview cost | Medium | **Partial.** See G and finding 4. |
| 8. Fork impact | Medium | **Fixed.** `ManagementSession.Workflows.cs:655–659` and the provider fork planners. |
| 9. Dashboard bulk limit | Low | **Fixed.** `WorkflowPages.cs:76–82,119–123`. |

### Original 18 management findings

The originally reported sequences for **1–8 and 10–18 are fixed**. Item **9 remains partial** because of blocker 1. Item 17’s original cross-generation page defect is fixed, with the separate navigation regression in finding 6.

The CLI remains consistent with the signal syntax in `docs/spec/19-cli.md:100`. I found no independent CLI regression.

### Deferred qualification items

| Item | Severity | Assessment and smallest next step |
|---|---|---|
| Dependency approximation after a crash | Medium | **Partial, documented limitation.** `WorkflowContext.cs:147–179`, spec 24:528. A replayed sibling can affect the frontier of new work. Exercise crash-and-replay fan-out during qualification. |
| Frontier CPU cost | Medium | **Missing measurement.** `WorkflowContext.cs:167–172,192–205`. Large fan-outs still cause repeated scans. Measure maximum supported fan-out under WF22. |
| SQLite revision-4 ordinary job seed | Medium | **Missing.** `tests/Runwick.Sqlite.Tests/SqliteWorkflowTests.cs:405–431`. The fixture preserves controls, receipts and audit rows. Seed and verify a pending ordinary job. |
| Released-binary rehearsal | High | **Missing release evidence.** `tests/Runwick.Postgres.Tests/MigrationTests.cs:207–249`, test plan:70. Exercise the released binary, incompatible-reader refusal, backup and restore. |
| Broad Redis interruption coverage | High | **Partial.** `tests/Runwick.Redis.Tests/RedisWorkflowTests.cs:571–622,751–888`. Add interruptions during result publication, consumption indexing and purge completion. |
| Atomic operator signal binding | High | **Partial and blocking.** See blockers 1 and 2. |

The revised 17-entry dependency rule is implemented at `WorkflowContext.cs:147–149`. The drain loop and pump counters are present at `WorkflowContext.cs:262–275` and `HandlerPump.cs:18–36,121–125`. Pending retirement is fenced on all three providers. I found no additional confirmed management defect in those changes.

The Redis `Lex` helper correctly frames the first bound by UTF-8 byte length, including embedded newlines. The dashboard source hash matches the committed hash. The source-only diff check passes. The generated JavaScript bundle has trailing whitespace at `dist/assets/app-BSyJ3qMv.js:98`.

## 5. Final recommendation

**Do not freeze `7b85e410` for P0–P3 yet.** Require two corrections:

1. Preserve the intended wait through buffered signal delivery.
2. Make payload-contract validation consistent with duplicate recognition and the actual delivery decision.

Run the new signal regressions on PostgreSQL, SQLite and Redis before reconsidering the handoff. The remaining findings are suitable for the adversarial pass and soak, with migration rehearsal and fault-injection evidence retained as release requirements.

**Base handoff: NO-GO. Release: NO-GO.**