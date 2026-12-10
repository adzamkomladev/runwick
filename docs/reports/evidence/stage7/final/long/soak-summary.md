# SP-029 P-10 soak, Phase 5 (shared host, verdicts informational)

Rate 280 jobs/s offered (Poisson), 16 slots, 10 ms handler, 0.2% of jobs fail on purpose and 2% retry once, retention cleanup on.

| Attempt | Database | Clean window (UTC) | Hours | Succeeded | Failed (by design) | Backlog at end | Lock waiters | How it ended |
|---|---|---|---:|---:|---:|---:|---:|---|
| 1 | Testcontainers PostgreSQL 18 | 2026-12-09 03:19 to 10:14 | 6.9 | 5,320,280 | 10,602 (0.20%) | 958 pending | 0 | Database container and its reaper deleted at 10:14 UTC by an outside cause; the run went on against no database and was stopped |
| 2 | s7-soak-pg (PostgreSQL 18, restart policy) | 2026-12-10 00:18 to 05:14 | 4.9 | 3,812,242 | 7,593 (0.20%) | 7 pending | 0 | Host rebooted for a kernel update at 05:15 UTC |

Neither attempt reached the end-of-run correctness analysis, because both were cut off from outside. Within each clean window the
state counts stayed steady, the backlog stayed small, and no lock waits were sampled. P-06s, rerun on s7-soak-pg before attempt 2,
passed: 1 run, 0 correctness violations.

The user chose on 2026-12-11 to release v0.3.0 on these results and run the full 24-hour soak after the release.
Raw samples stay on the host (sp029-attempt1/, sp029/); only logs are committed.
