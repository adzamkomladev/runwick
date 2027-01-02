# SQLite settlement statement reuse

**Decision pending.** Keep this experiment outside the production driver until it passes the short-workflow and competing-work profiles. The [driver patch](sqlite-settlement-cache-driver.patch) and [tests](sqlite-settlement-cache-tests.patch) apply separately.

The serialized writer currently prepares fixed SQL again for every workflow claim, checkpoint and finish. These operations use a managed transaction, so the existing command cache treats them like caller-owned staging. The patch opts in only the writer's workflow settlement group. Each command receives the current transaction and parameters. Release clears the managed parameters and detaches the transaction, including on an exception. When parking a run, timer dispatch happens before obtaining the cached update so a failed dispatch cannot leave it holding a rolled-back transaction. Caller-owned transactions and dynamic queries stay uncached.

## Observed effect

The [native preparation counts and test results](sqlite-settlement-cache.json) cover four sequential one-step workflows on a fresh SQLite file. SQLite's authorizer fires during preparation. The probe counts one operation per selected statement, using a single named column for each update. Each run returned its own value, the step body ran four times in total and each run stored one step.

| Selected statements | Before | Candidate |
| --- | ---: | ---: |
| Claim update and activation insert | 8 | 2 |
| Checkpoint fence, step and step-attempt inserts | 12 | 3 |
| Finish update | 4 | 1 |
| Total preparations observed | 24 | 6 |

The six counts exclude other SQL. They establish that these statements were prepared once per writer connection in this exercise. They do not predict a rate improvement. SQL still executes and checks authority each time. The transaction boundaries, individual savepoints, lock acquisition, commit, receipt checks, wake policy, renewal slots and queue scheduling are unchanged. SQLite can keep the last bound native values for a prepared statement until it is rebound or finalized. Check resident memory under larger payloads as well as the short-run profile.

The same test binary ran against both drivers. Of the 89 top-level DLL and JSON files compared, only `Runwick.Sqlite.dll` changed. The initial prototype passed 90 existing and new checks, yet a targeted fault revealed that failing to stage a timer could leave its cached update holding the retired transaction. The new regression case reproduced that retention, then passed after the timer change. It also checks that rollback restores the original revision and leaves no stored wait. The final candidate passed all 91 selected SQLite tests, including process-kill recovery, lost replies, grouped rollback, stale lease rejection, mixed valid and stale lease renewals, staged-start isolation and ordinary dispatch grouping.

## Reproduction and promotion conditions

In a disposable copy at the recorded source hashes, restore the SQLite test project in locked mode. Apply the tests. Run the test filter in the evidence in Release. The preparation-count case should fail with six counts of four. Apply the driver patch and repeat. For a strict comparison, keep the same built tests for both variants and replace only the SQLite driver assembly. The test names and hashes are recorded in the evidence.

Use the [short-workflow comparison](../../short-workflows-2026-12-27.md) on an idle host with a fresh local SQLite file per arm, WAL and FULL synchronization, using its one-slot, sixteen-slot and mixed profiles. Keep every other assembly and the workload identical. First require five alternating control pairs with all ratios in 0.95–1.05. If stable, screen five alternating pairs and confirm with seven fresh pairs. Require at least 10% more confirmed workflows per second at sixteen slots, no serial loss, and no guard regression over 5%. Compare claim, checkpoint and run p99. For the mixed profile, separate ordinary-job and workflow p99 for both acceptance and completion. Require all twelve long jobs to renew, retain at least 25 seconds of safety margin, check the longest renewal call and reject any lost authority, skipped work, mismatched identities or committed steps, errors, refusals or unresolved outcomes.
