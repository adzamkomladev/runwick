# Runbook: upgrading Runwick

Normative rules: [spec 23](../spec/23-upgrades.md). This page is the procedure. **Every step names the command or test that proves it.** The commands were run on 2026-11-08 against PostgreSQL 18 (container `runwick-pg`) and a SQLite file; the output is in [transcript-2026-11-08.txt](transcript-2026-11-08.txt), and [run-runbooks.sh](run-runbooks.sh) repeats the run.

Read this first: **a Runwick binary works with exactly one store revision.** The moment the new revision is published, the previous binary cannot run at all (creation or settlement), and there is no downgrade. The way back is the backup from step 1 (see [restore](restore.md)). Plan for downtime of new work, not for a rolling upgrade.

The commands use the CLI of the **new** release for `migrate` and of the **currently deployed** release for `store …` while the old schema is still in place (the `store` commands only touch the application gate rows, which have not changed shape). Replace `RUNWICK_STORE` with the name of an environment variable holding the migration-role connection string. `--provider sqlite` works the same way on a SQLite file, and `--provider redis` on a Redis server (the variable then holds the Redis configuration string).

## Before you start

- You have the migration-role credentials (the runtime role cannot do any of this).
- You know which processes use the store: workers, producers, schedulers, dashboards, CLI hosts. You can stop each of them. Runwick cannot do this for you and cannot prove that you did ([spec 23 §6](../spec/23-upgrades.md)).

## Steps

### 1. Back up

PostgreSQL: `pg_dump -Fc <database> > before-upgrade.dump`. SQLite: stop all processes on the file, then copy `runwick.db` (and `-wal`, `-shm` if present) or use `sqlite3 runwick.db ".backup before-upgrade.db"`. Redis: take an AOF/RDB copy per your own procedure.

Proof: `pg_dump -Fc` ran in the transcript (294,618 bytes) and was restored in [restore step 3](restore.md#3-restore-it-somewhere-else). The restore is exercised by tests UPG-09.

### 2. Look, then drain

```
runwick store status    --provider postgres --connection-env RUNWICK_STORE
runwick store admission --provider postgres --connection-env RUNWICK_STORE --mode drain
```

`store status` shows the store revision, the revision this CLI expects, each application's admission mode, and the counts of owned leases and worker presences. Drain stops all new work (dispatch, reserve, begin, schedule materialization, retries) and lets running work renew and finish. Add `--application NAME` for one application.

Proof: transcript "upgrade.md step 2" (drain applied, revision bumped); tests UPG-04 (`UpgradeContractTests`, all three drivers) and PGX-01 (`RateGateRaceTests`: drain racing every command family); UPG-03 (a long caller transaction makes the change wait up to 5 s, then fail with `migration_lock_timeout` and nothing changed).

If you try maintenance before drain you get `drain_first` (transcript, exit 1). If `migration_lock_timeout` appears, a business transaction that stages jobs has been open for more than 5 s: wait for it, then repeat.

### 3. Wait for work to settle, then stop every old process

Run `store status` until `ownedLeases` is 0, or decide to abandon what remains (an abandoned lease expires and is recovered later by the new version). Then **stop the old workers, producers, schedulers and dashboards yourself.** Do not read `expiredWorkerPresences` or an expired lease as "stopped": a paused or partitioned process looks identical.

Proof: tests UPG-08 (`Expired_presence_and_leases_are_reported_never_taken_as_proof`, PostgreSQL and SQLite): drain does not wait for handlers; status keeps showing the lease and carries the "unverified" notice.

### 4. Migrate

```
runwick migrate --provider postgres --connection-env RUNWICK_STORE
```

Prints the store ID, the revision and the phases it applied. Safe to repeat: a second run applies nothing. If it fails:

| Code | Meaning | Do |
|---|---|---|
| `migration_connection_lost` (exit 4) | The session holding the migration lock died | Run again; it resumes from the ledger. Transcript: killed at 20 ledger rows (revision 11), second run applied the rest to 17 |
| `migration_lock_timeout` / `migration_lock_unavailable` (exit 4) | Another migrator or a long transaction | Wait, run again |
| `schema_validation_failed` (exit 1) | A real object differs from what this release expects (an invalid index, a changed function body) | Do not force. The store stays at the last good revision in mode `normal` and no binary can run on it. Read the message, repair or restore, run again. Test UPG-05 |
| `migration_checksum_mismatch` (exit 1) | A released migration was changed | Stop. You are running a different build than the one that migrated this store |
| `migration_unknown` (exit 1) | The store is **newer** than this CLI | You are rolling back. Use the matching older CLI, or restore ([restore](restore.md)) |

Proof: transcript "interrupted first install" and "migrate again"; tests UPG-01 (session loss with a second migrator waiting) and the INIT-01 kill-after-every-phase cases, UPG-05, UPG-06.

### 5. Reopen admission

```
runwick store admission --provider postgres --connection-env RUNWICK_STORE --mode open
```

The order is **migrate, reopen, start**. Reopen **before** starting the new processes: a process that starts while its application is drained is refused at startup, because registering its queues is a creation path. The refusal is a clear, retryable error (`AdmissionClosedException`: "Startup refused: the application's admission is closed (application_draining). Reopen it with 'runwick store admission --mode open', then start this process again."). A host that lets it escape from `StartAsync` stops with that message in its log; the sample scenario host catches it and exits with code 75 (retryable). Nothing was written, so reopening and starting again is all that is needed. Between reopening and starting, nothing can run, and the old binary is already refused by the revision gate.

Proof: scenarios SCN-25, SCN-26, SCN-27 (`samples/run-scenarios.sh SCN-25 SCN-26 SCN-27`, PostgreSQL, SQLite, Redis): a process started while drained exits 75 with that message; after `--mode open` a new process starts and the running worker serves work again. The earlier transcript ("while drained") shows the old, unhandled crash.

Proof: transcript "upgrade.md step 6"; UPG-04.

### 6. Start the new processes

Start workers, then producers, then dashboards. Check `runwick doctor --connection-env RUNWICK_STORE` (the revision check passes when the CLI and store agree) and `store status`.

Proof: transcript: sample host `--dispatch 2` → "2 succeeded"; CLI-08 (`doctor`).

### 7. If a schedule uses a new evaluator profile or time-zone data

Only after **every** scheduler host runs the new release, edit the schedule definitions to the new profile (a forward cutover). A host that lacks the profile skips that schedule locally and says so; it never marks it for review. After a long drain, check the schedule's misfire policy: skipped or caught-up fires follow it. See [spec 23 §9](../spec/23-upgrades.md). Proof: SCHED-11, SCHED-13 and the drain case (`UpgradeTests.A_drain_pauses_materialization_without_moving_the_cursor`).

## From v0.4.0 to the development build

Back up the store, drain with the installed CLI and stop all old processes. Follow steps 1 to 6 with the new CLI for migration and reopening admission. Check for PostgreSQL revision 36, SQLite revision 6 or Redis layout 4.

- PostgreSQL revision 35 rebuilds the active workflow index under a table lock. Allow time for it during the maintenance window. Before revision 36, record any custom grants or restrictions on `runwick.renew_v1` and `runwick.renew_many_v1`. Reapply them to the replacement signatures before reopening admission.
- PostgreSQL revision 36 and SQLite revision 6 add nullable fields for lease observations and stops before named steps. Existing runs need no backfill.
- Upgrade all workers before arming a named stop. Redis keeps the same layout number. An old writer can discard a stop when saving a run. Keep every old Redis workflow writer offline, including producers, signal senders and management hosts.

To roll back, stop the new processes and restore the pre-migration backup with the original binaries. See [Upgrading to workflows](../Runwick.Docs/content/docs/upgrading-to-workflows.mdx) for the application rollout.

## From v0.3.0 to v0.4.0 (workflows)

**Development builds:** the unreleased revisions 34 (PostgreSQL), 5 (SQLite)
and 4 (Redis) changed during testing without another revision bump. A matching
number on an earlier development store does not guarantee compatible indexes
or records. For a fresh rehearsal, use a new store or restore the original
v0.3.0 backup into a separate instance. Rebuild any test templates as well.

In place on all three stores: PostgreSQL revision 33 to 34, SQLite revision 4 to 5, Redis layout 3 to 4. The migration adds the workflow tables (or keys) and does not rewrite any job, receipt or event. Use steps 1 to 6 as written: back up, drain, wait, stop every old process, `migrate` with the v0.4.0 CLI, reopen, start workers then producers. On Redis the migrator reports the phase `layout-4` and answers `intent_pending` while an application has an unfinished write; wait and run it again. Switch workflows on afterwards, one queue at a time (see the docs page "Upgrading to workflows"). To go back, restore the pre-migration backup with the v0.3.0 CLI and binaries; no v0.3.0 binary can run on the new revision.

## PostgreSQL from v0.2.0 to v0.3.0

v0.3.0 needs a fresh store at revision 33. Running `migrate` against layout 1 returns `schema_validation_failed`.

1. Back up the old database using step 1. Stop producers, schedulers and relays. Keep the old workers running until the backlog is clear. Account for delayed jobs, then enter drain mode using step 2 and stop every old process.
2. Create an empty database or rename the old schema with `ALTER SCHEMA runwick RENAME TO runwick_layout1;` as its owner. Keep the old store available for history and rollback.
3. Set `RUNWICK_STORE` to the new store. Run v0.3.0's `migrate` from step 4, then run `runwick doctor --provider postgres --connection-env RUNWICK_STORE`. Verify revision 33 and configure the new processes to use that store before starting them in the order in step 6.
4. Recreate any schedules that should continue. Existing jobs, schedule records and history stay in the old store. If cutting back, stop the new processes, make the old store available as `runwick`, and reopen it with the old CLI. Reconcile work accepted on the new store before resubmitting it.

## Redis: from a layout-2 store (before v0.2.0)

Redis layout revision 3 has no in-place upgrade from revision 2. Stop producers, let workers clear the queue and then enter drain mode. Stop every old process, migrate on an empty Redis and follow step 6. Keep the old Redis as long as you need its jobs and history. v0.2.0 Redis stores already use layout 3.

## If it goes wrong

- **Before step 4 finished:** nothing changed shape. Reopen (`--mode open`) and keep running the old version.
- **After step 4:** the old version cannot run. Restore the step 1 backup, run the old version and the old CLI ([restore](restore.md)). Work done after the backup is lost.
- **A process from before is still running:** its next call is refused (the revision gate after a migration, `store_identity_mismatch` after a re-identification) and nothing is written. Stop it anyway.
