# WF21 on redis: upgrade rehearsal from v0.3.0

Commit fa6c1df7, Runwick 0.3.0 (revision 3) to 0.3.0 (revision 4), 2026-12-13T10:49:25Z. Verdict: **PASS**.

Binaries come from packages only: the fixture eng/evidence/Wf21Fixture.cs built on Runwick 0.3.0 and on this branch,
the Runwick.Cli 0.3.0 tool and this branch's single-file CLI. Steps follow docs/runbooks/upgrade.md and restore.md.

- PASS this branch packs (eng/check-release.sh)
- PASS the fixture builds on Runwick 0.3.0 packages
- PASS the fixture builds on this branch's packages (with workflows)
- PASS the Runwick.Cli 0.3.0 tool installs
- PASS the new single-file CLI publishes (eng/smoke-cli-publish.sh)
- PASS v0.3.0 creates the store and seeds finished, pending, scheduled and running jobs; its worker is killed holding a lease
- PASS the v0.3.0 store is at revision 3
- PASS runbook step 2: drain (v0.3.0 CLI)
- PASS drained: a new v0.3.0 process is refused at startup (admission closed)
- PASS runbook step 3: status shows the killed worker's lease (abandoned, it expires)
- PASS runbook step 1, with every process stopped: backup
- PASS maintenance (v0.3.0 CLI)
- PASS maintenance: a new v0.3.0 process is refused at startup
- PASS an injected failure makes the new migrate fail with the documented code
- PASS the failed migration leaves the store at revision 3
- PASS reopened, the store is usable by v0.3.0: a new job runs (written after the backup)
- PASS drain and maintenance again before the real migration
- PASS runbook step 4: the new CLI migrates in place
- PASS the store is at revision 4 with the same store ID
- PASS runbook step 5: reopen (new CLI)
- PASS the v0.3.0 binary is refused at revision 4
- PASS the v0.3.0 CLI's migrate answers migration_unknown
- PASS every job survives and finishes on the new binary (finished, pending, scheduled, the killed worker's, the after-backup one)
- PASS no workflow table, index, constraint or function is missing: the upgraded schema equals a fresh migration
- PASS the new CLI's doctor passes on the upgraded store
- PASS new build: two parked runs (signal, timer) and one inside a step, then SIGTERM
- PASS the forward step: migrate again applies nothing
- PASS after the restart with v2 beside v1: the parked runs wake and finish on v1 (signal, timer, interrupted step); a new run starts on v2
- PASS restore step 1: drain and maintenance (new CLI)
- PASS restore step 3: the pre-migration backup is restored over the store
- PASS the restored store is at revision 3 with the original store ID
- PASS restore step 5: reopen with the v0.3.0 CLI
- PASS the new binary does not take the reopened restored store as ready (refused)
- PASS the new CLI's doctor does not pass the restored store: store.migration warns "run migrate"
- PASS restore step 6: v0.3.0 finishes every pre-backup job; the job written after the backup is gone
- PASS a Redis without the AOF-always profile: migrate refuses and doctor does not pass

Forward change: this branch has no store revision after 4, so the supported forward change is a restart with version 2 of the workflow deployed beside version 1 (migrate run again first).

Reconcile (restore step 6), written after the backup and lost by the restore: after-backup 01a26f03-701f-7d63-b261-b70b55eb79e2;wf-signal 01a26f04-a326-7ea4-b33a-0734a1312dd7;wf-timer 01a26f04-a419-74aa-967a-9243910e6f4c;wf-active 01a26f04-a421-754e-afa4-6c99157dd32a;

Is an unsupported profile ever reported as ready? No. Checked: the v0.3.0 binary
and CLI at revision 4, the new binary at revision 3 after the restore (refused), the new CLI's doctor there (store.migration
warns "run migrate", as 19 §7 specifies, and is not a pass), and a Redis without the AOF-always profile.

Files: log.txt (every step's output), seed.txt, wf-start.txt, ids.txt (job and run IDs by kind).
