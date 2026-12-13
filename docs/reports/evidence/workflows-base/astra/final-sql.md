# Final SQL workflow store review

Reviewed `570a00a6 → 779498f9` against `re-sql.md`, workflow spec 24, and the retention and provider requirements.

**Verdict: hold the base handoff.** The fixes resolve most of the previous defects, but the new chunked purge introduces a way to reactivate an expired run and subsequently delete its live history. The on-demand reads also have ownership and missing-value gaps.

| Previous SQL findings | Count |
|---|---:|
| Fixed | 8 |
| Partial | 6 |
| Missing | 0 |

File references beginning with `Pg` are relative to `src/Runwick.Postgres/Store/`, and those beginning with `Sqlite` are relative to `src/Runwick.Sqlite/Store/`.

## Standards

### 1. High — An expired run can restart while its history is being purged

**New regression. High confidence. Reproduced using SQLite SQL.**

- `PgStore.Retention.cs:293–300,332–387`
- `SqliteStore.Retention.cs:248–256,286–330`
- `PgWorkflowStore.Control.cs:64–88,195–224`
- `SqliteWorkflowStore.Control.cs:60–83,190–224`

Spec 24 §17.6 requires immediate refusal of expired detail and protects active runs from deletion.

1. Cleanup marks a completed run expired, clears its input and result, and exhausts its batch budget.
2. The run retains its revision and some step rows.
3. An operator submits a rerun using the original revision and a surviving step.
4. Neither store checks `detail_expired_at` when deciding the command. The run becomes ready.
5. The next purge selects the marked run without checking its current state and deletes its remaining records.

My SQLite reproduction produced these states.

| Stage | State | Revision | Generation | Input bytes | Steps |
|---|---|---:|---:|---:|---:|
| Before expiry | completed | 5 | 1 | 2 | 2 |
| Marked | completed | 5 | 1 | 0 | 2 |
| Rerun | ready | 6 | 2 | 0 | 1 |
| Next purge | ready | 6 | 2 | 0 | 0 |

Compensation can also select surviving targets. The activation handler subsequently attempts to deserialize the cleared input at `WorkflowActivationHandler.cs:110`.

**Smallest fix:** Include expiry in the locked `RunRef`. Refuse detail-dependent commands and previews when expired, preserving command receipt replay. Make the purge defensively reject an active run. Add a regression test that submits rerun and compensation between batches.

**Release blocker.**

### 2. Medium — PostgreSQL steps pages can mix generations

**New regression. High confidence.**

`PgWorkflowStore.Management.cs:27–35,162–190`  
`PgWorkflowStore.cs:32–43`  
`src/Runwick/Management/ManagementSession.Workflows.cs:439–451`

The page reads the run head and steps in separate statements under the default READ COMMITTED transaction.

A request with a generation-1 cursor reads the generation-1 head. A concurrent rerun advances the generation and replaces steps before the page query executes. The cursor check accepts the old generation while the page can contain new-generation rows.

This violates spec 24 §17.2. SQLite already uses one reader snapshot.

**Smallest fix:** Read the head and page from a repeatable-read snapshot or hold a shared run lock through the page queries.

### 3. Medium — SQLite busy handling still differs from the runner

**Re-check 5 — Partial. High confidence.**

`SqliteWorkflowStore.cs:37–104`  
`SqliteWorkflowStore.Steps.cs:26–51,63–79,87–96`  
`SqRunner.cs:17,122–154`

The lane permit, deadline-aware BEGIN wait and same-transaction COMMIT retry are improvements.

Two discrepancies remain.

- Ordinary workflow BEGIN retries five times with a different backoff. Transactional steps have no BEGIN retry. Spec 20 §4.1 adopts the three-retry policy of PostgreSQL P-13.
- An exhausted busy COMMIT is a known rollback after disposal. The transactional-step path nevertheless enters ambiguous-commit verification. If reacquiring the writer fails, it reports an unknown outcome.

**Smallest fix:** Share the runner's retry policy and return a known busy rollback directly as `StoreNotAppliedException`.

### 4. Medium — History and step paging still repeat substantial work

**Re-check 14 — Partial. High confidence.**

`PgWorkflowStore.Management.cs:177–208`  
`SqliteWorkflowStore.Management.cs:113–141`

Neither migration supplies indexes matching the new step and history pagination orders. Each step page also reads every step ID and every wait dependency.

SQLite's query planner reported `USE TEMP B-TREE FOR ORDER BY` for both page queries against the migrated schema.

**Smallest fix:** Add indexes on `(run_id, ordinal, step_id)` and `(run_id, resulting_revision, command_id)`. Use separate first-page and subsequent-page predicates. Update PLAN-04 accordingly.

## Spec and recovery correctness

### 5. High — An expired owner can still fetch replay values

**New regression. High confidence.**

`PgWorkflowStore.cs:371–389`  
`SqliteWorkflowStore.cs:377–396`  
`src/Runwick/Workflows/WorkflowContext.cs:601–639`

Both stores check `owner_attempt` and `state = 'running'`. Neither checks the backing job's current attempt or lease expiry.

A worker stalls after claiming. Its job lease expires, but the replacement activation has not claimed the run yet. The stale worker resumes and successfully reads a deferred result. Handler code can then progress toward another external effect before its next fenced write fails.

I confirmed that SQLite's new read predicate accepts a running run with a matching owner even when the live-job predicate rejects it.

The PostgreSQL shared lock and SQLite reader snapshot correctly protect against a replacement owner already installed before the read.

**Smallest fix:** Apply the existing live-job predicate to `ReadValuesAsync`. PostgreSQL should check it after acquiring the run lock. SQLite should check it within the reader snapshot using the current store clock. Add tests for expiry before takeover and ownership replacement.

### 6. High — Commit verification can mistake another activation's success for its own

**Re-check 1 — Partial. High confidence in the SQL predicate, medium confidence in the production race.**

`PgWorkflowStore.Steps.cs:68–88,118–122`  
`SqliteWorkflowStore.Steps.cs:63–84,100–102`

The original pending-checkpoint reproduction is fixed. Verification now requires `succeeded` and the expected try number.

A remaining sequence is possible.

1. Attempt A's transactional step fails at COMMIT and rolls back, leaving no committed try.
2. Verification is delayed long enough for ownership to change.
3. Attempt B executes the same step. Because A's try rolled back, B also uses try number 1.
4. B commits a different result.
5. A's verification finds a successful try 1, marks its own step saved and returns A's local value.

I reproduced the predicate behavior with a deferred SQLite constraint.

| Verification point | Matching checkpoint rows |
|---|---:|
| After A rolls back | 0 |
| After B commits try 1 | 1 |

Only B's business row existed.

**Smallest fix:** Verify ownership and generation under the verification lock. If the owner changed, stop A with `workflow_ownership_lost`. A persisted checkpoint attempt ID would provide stronger proof.

### 7. Medium — SQLite still samples the lease clock before checkpoint serialization

**Re-check 3 — Partial. High confidence.**

`SqliteWorkflowStore.Steps.cs:41–44`  
`SqliteWorkflowStore.cs:465–473`  
`src/Runwick/Workflows/WorkflowContext.cs:701–720`

A body that itself runs past expiry is now correctly rejected. However, `NewTx` samples time before `step.Checkpoint!` serializes the result.

A body can return immediately before expiry, then spend the remaining lease serializing its result while holding the SQLite writer. The subsequent fence uses the earlier timestamp.

**Smallest fix:** Build the checkpoint first and refresh the clock immediately before `SaveStep`.

### 8. Medium — A missing result at claim becomes a default value

**New gap. High confidence in behavior.**

`PgWorkflowStore.cs:403–426`  
`SqliteWorkflowStore.cs:408–430`  
`src/Runwick/Workflows/WorkflowContext.cs:583–590,601–605,1293–1304`

The new read path correctly faults when an explicitly deferred value disappears before retrieval.

However, if a successful step already has SQL `NULL` at claim time, both stores set `Deferred = false`. Replay returns `default(T)` without attempting a read. A successfully resolved child workflow has the same problem.

I confirmed the SQLite projection produces a successful step with a null result and `Deferred = false`.

This requires inconsistent stored data. Ordinary successful results, including serialized JSON `null`, have bytes.

**Smallest fix:** Validate required result presence when loading metadata. Reject inconsistent successful steps and successful child-workflow waits as store faults. Exempt records that legitimately carry no result, such as undo markers and child jobs.

### 9. Medium — Chunked purge still performs whole-history scans and undercounts bytes

**Re-check 13 — Partial. High confidence. Reproduced in SQLite.**

`PgStore.Retention.cs:264–284,322–325`  
`SqliteStore.Retention.cs:219–239,278–282`  
`SqliteWorkflowStore.Control.cs:373–382`

Normal oversized step histories now span batches. The initial sizing query still sums and counts every record of every candidate before marking anything.

SQLite measurements of that query showed the following growth.

| Inbox records | SQLite VM instructions |
|---:|---:|
| 100 | 960 |
| 1,000 | 8,149 |
| 10,000 | 80,149 |

A PostgreSQL timeout before the mark commits can repeatedly prevent progress. SQLite holds its writer throughout that work.

Both stores also charge zero bytes for superseded records containing entire previous results. In SQLite, two superseded 256 KiB results occupied **1,049,156 bytes** of JSON and counted as zero against the purge budget.

**Smallest fix:** Mark using the run head's size, then account for records as each bounded chunk is deleted. Include superseded result bytes. Avoid whole-history sizing before the first durable mark.

### 10. Medium — Timer recovery can still starve under sustained load

**Re-check 12 — Partial. High confidence.**

`PgWorkflowStore.cs:1055–1071`  
`SqliteWorkflowStore.cs:1034–1049`

The child and active-run sweeps now capture their end keys. Timer recovery still advances against a moving current-time bound.

An earlier timer is initially healthy when scanned. Its job subsequently disappears. If at least one full page of later timers becomes due between passes, the cursor keeps advancing and never returns to the lost timer.

I reproduced five consecutive full SQLite pages with the earlier timer remaining behind the cursor. The sequence can continue indefinitely.

**Smallest fix:** Capture a fixed timer sweep endpoint, preferably its highest due tuple, and wrap after reaching it.

### 11. Medium — Consumed-message replay scales quadratically

**New performance regression. High confidence.**

`PgWorkflowStore.cs:385`  
`SqliteWorkflowStore.cs:391–396`  
`src/Runwick.Postgres/Sql/0002_workflows.sql:127–137`  
`src/Runwick.Sqlite/Sql/0005_workflows.sql:118–128`

Consumed payloads are now fetched by `consumed_by_wait`. Neither schema indexes that lookup.

A replay of many sequential event reads issues one lookup per wait. Each lookup can scan the run's inbox again.

| Inbox records | SQLite VM instructions for one lookup |
|---:|---:|
| 100 | 419 |
| 1,000 | 4,013 |
| 10,000 | 40,013 |

**Smallest fix:** Join the saved wait's message ID to the existing unique inbox index, or add an index on `(run_id, consumed_by_wait)`.

### 12. Medium — Management detail retains the original full-history load

**Re-check 14 — Partial. High confidence.**

`PgWorkflowStore.Management.cs:104–158`  
`SqliteWorkflowStore.Management.cs:147–199`  
`src/Runwick/Management/ManagementSession.Workflows.cs:325–341,888–899`

Claims and the dedicated step/history pages have improved considerably. Ordinary management detail still loads every step result, child result, inbox payload and history row. Signal validation invokes the same full read.

During chunked expiry, the management detail path can also return shrinking step counts and offer actions based on residual rows.

**Smallest fix:** Supply a metadata-only detail projection and targeted queries for signal validation and reveals. Short-circuit detail retrieval immediately after observing expiry.

### 13. Medium — A paused timer loses its wait-duration observation

**Earlier engine 7 — Partial. High confidence. Reproduced in SQLite.**

`PgWorkflowStore.cs:290–327,337–360`  
`SqliteWorkflowStore.cs:296–333,343–365`  
`src/Runwick/Workflows/WorkflowTelemetry.cs:49–55`

A timer fires while its run is paused. Claim resolves the wait, changes the run to ready and returns without persisting the timer's wait ID. Resume subsequently stages a normal activation with no timer ID.

The resulting SQLite state was `ready`, `woke_waits = NULL`, and the sleep was `resolved`. The next claim cannot report that wait.

Signals and explicit operator wakes correctly persist their IDs.

**Smallest fix:** Append the fired timer ID to `woke_waits` before returning from the paused branch.

## Previous finding disposition

The table covers all fourteen numbered findings in `re-sql.md`. Fixed entries have high confidence from source inspection.

| # | Severity | Status | Evidence |
|---|---|---|---|
| 1 | High | Partial | Pending rows no longer prove commit. Another activation can supply the matching try. See finding 6. |
| 2 | High | Fixed | `PgWorkflowStore.cs:455–468` locks the run before checking the live job. A lock held across lease expiry now causes refusal. |
| 3 | High | Partial | The body's stale timestamp is fixed. Checkpoint serialization remains outside the refreshed fence. See finding 7. |
| 4 | Medium | Fixed | `PgWorkflowStore.cs:207–221`, `SqliteWorkflowStore.cs:225–240` gate staged starts before binding access, including identical starts. |
| 5 | Medium | Partial | Permits and same-transaction COMMIT retries are present. Retry and classification differences remain. |
| 6 | Medium | Fixed | `PgWorkflowStore.Steps.cs:91–111` clears temporary objects, advisory locks and session settings, and clears the pool on cleanup failure. |
| 7 | High | Fixed | `PgWorkflowStore.Control.cs:248`, `SqliteWorkflowStore.Control.cs:247` preserve the authorized destination queue. |
| 8 | High | Fixed | `PgWorkflowStore.cs:1059–1071`, `SqliteWorkflowStore.cs:1037–1049` exclude members and page by the complete timer tuple. SQLite reached the 101st tied wait on page two. |
| 9 | High | Fixed | `PgWorkflowStore.Control.cs:458–463`, `SqliteWorkflowStore.Control.cs:447–450` reject pending steps before the cut in previews and commands. |
| 10 | High | Fixed | `PgWorkflowStore.cs:126,308–311`, `SqliteWorkflowStore.cs:167,314–322` suppress closed-run deadlines and preserve active compensation waits. |
| 11 | Medium | Fixed | Both fork paths compute `StartDigest` with input, pinned version, authorized queue and effective timeout. |
| 12 | Medium | Partial | Indexed timer ranges, stable candidate time and finite active/child sweeps work. Timer sweep starvation remains. |
| 13 | Medium | Partial | Resumable deletion exists. Expiry/control exclusion, sizing and byte accounting remain incomplete. |
| 14 | Medium | Partial | Metadata claims and dedicated paged reads work. Management detail and replay scaling remain incomplete. |

The earlier parallel-fault precedence finding is **fixed** at `WorkflowContext.cs:360–376`. Unresolved commits and lost ownership now supersede an earlier ordinary fault.

I found no regression in the previously accepted savepoint rollback, continuation deduplication, child-job retention, inherited compensation refusal, expired-result reporting or SQLite audit sequence preservation.

## Rejected engine finding and intentional deferrals

| Item | Judgment | Release impact |
|---|---|---|
| Engine 10b, saved serial steps reordered | **Accept rejection.** Spec 24 §2.4, lines 83–89, explicitly permits reordered saved operations. Comparing replay completion order would reject legitimate parallel histories. Identity, digest and skipped-history checks remain necessary. | No independent blocker. |
| Engine 19, approximate crash dependencies | **Medium.** `WorkflowContext.cs:122–146`, spec 24 §19.8. A replayed sibling can become an extra dependency. Separate diagnostic edges from mandatory replay prerequisites. | Known gap unless it causes an unchanged handler to fail or permits a skipped effect. |
| Frontier scanning CPU | **Medium.** `WorkflowContext.cs:132–147,645–652`. Long histories repeatedly scan collections. Index the frontier and read-ahead positions. | WF22 qualification required. |
| SQLite revision-4 job fixture | **Medium.** `SqliteWorkflowTests.cs:321–363` now covers receipts and deleted audits. It still lacks an ordinary job fixture. My independent SQLite migration preserved a pending job, generation and payload. | Add the regression fixture before release. |
| Released-binary rehearsal | **High coverage gap.** `MigrationTests.cs:207–249` temporarily changes the revision and installs stand-in tables. Run the actual v0.3.0 binary, upgrade, incompatible-reader and restore rehearsal. | WF21 release gate. |
| Broad Redis interruption coverage | **Medium coverage gap.** `RedisWorkflowTests.cs:571–624,705–751` covers selected interruptions. Extend through publication boundaries for the remaining transitions. | Required provider fault evidence before release. |
| Atomic signal binding | **High.** `ManagementSession.Workflows.cs:888–899,947–954`. A wait can be replaced between validation and delivery. Pass expected wait identity and revision into the locked store operation. | Release blocker for the advertised wait-bound guarantee. |

One additional earlier coverage gap remains. `tests/Runwick.Outbox.Tests/WorkflowOutboxTests.cs:22–49` still covers duplicate staging against PostgreSQL. WF12 and the provider conformance gate require lost acknowledgments and all six SQL-source/destination combinations.

## Verification

I inspected the requested diff, surrounding store code, engine integration, migrations, tests and relevant specifications. I ran SQLite 3.45.1 in-memory SQL checks covering migration preservation, purge interleaving, commit verification, owner predicates, missing values, timer pagination, paused timers, query plans and query costs.

The PostgreSQL findings are based on source inspection. No live PostgreSQL server was available. I did not run the .NET integration suite. No files were edited.

## Final verdict

**Do not sign off on the base at `779498f9`.**

Fix the expired-run reactivation path first, followed by commit verification across ownership changes and the replay-value fence. Complete the purge budget corrections and add regression tests for these cases.

The remaining performance and rehearsal work can be tracked through post-base qualification once the correctness blockers are closed. The current base still violates the B8 requirement against unresolved data loss and stuck runs.