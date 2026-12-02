# Task: six 30-minute steady runs with worker kills (Stage 6, step 2)

Goal: run `steady_kills.py` once for each of redis, postgres, sqlite at rates 100 and 500 (six runs, 1800 s each, 2 kills), one after another, and report each run's `.summary.json`.

- Worktree: /root/work/Spindle-stage6 (build exists: tests/Runwick.Workloads/bin/Release). Do not edit or rebuild code.
- Output dir: /root/work/Spindle-stage6/docs/reports/evidence/stage6/steady-kills/results
- Stores: containers bench-redis (127.0.0.1:56392) and bench-pg (55499) are running; the script defaults match them. PostgreSQL needs
  `--conn 'Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres'`. SQLite needs nothing.
- Command per run (from the worktree): `python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store S --rate R --out <output dir> [--conn ...]`
- Run in the background with nohup, one at a time, in this order: redis 100, redis 500, postgres 100, postgres 500, sqlite 100, sqlite 500. The script waits for a quiet host itself.
- Quiet-host rule: never start anything else CPU-heavy (no builds, tests, other benches) while a run is going.
- If a run fails (exit 1), keep going with the next; if the store container is down, `docker start` it and retry that run once.
- Report: for each run, passed or not, the six checks, offered/accepted, jobsRunMoreThanOnce, rerunsAfterCrash, offerToPickupMs p99, offerToFinishMs p99, durableCompletionsPerSec. Quote the numbers from the JSON; do not guess.

## Update (after the first two runs)
The script now uses 64 slots at rates above 100 (the first redis 500 run was capped by 16 slots × 50 ms = 320 jobs/s and is invalid). Keep going in the same order; when the six are done, also rerun `redis 500` into the same results dir (move the old redis-500.* files to results/invalid-16-slots/ first).
