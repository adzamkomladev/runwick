# Stage 7 progress log (Codex)

Update this after every step. Guide: `docs/plans/queue-throughput-stage-7-handoff.md`.

## Current

- **Phase / step:** Phase 5 final qualification. The user confirmed the existing worker defaults for all three stores.
- **Last result:** Windows SQL-08 passed in CI runs 47897353464 and 47898029496. The first run exposed a RID-specific locked restore error in the CLI smoke. The second exposed a Windows path comparison error in the package checker. Both are fixed in the qualification branch and await CI. Benchmarks are running in 47897269477 (same-host against v0.2.0) and 47898412145 (per-library).
- **Next step:** Collect Terra 6.1 Linux suites and conformance. DeepSeek V4.1 Flash through OpenCode has queued the steady worker-kill checks, G-2 workloads and SP-029, including the 24-hour soak. The local workloads start after the Linux suites clear the host.
- **Waiting for the user:** Nothing.
- **Updated:** 2026-12-07 19:07 UTC.

## Log

- 2026-12-07. The user marked PostgreSQL and Redis complete and requested Phase 3. The Phase 2b Redis thread-hop investigation is outside this turn.
- 2026-12-07. Gate R1 closed with the Redis performance gap documented in `docs/reports/queue-stage7.md`.
- 2026-12-07. The user accepted the measured SQLite limits and directed work to Phase 4.
- 2026-12-07. Completed the Phase 4 matrix and extended qualification. The results and decision are in `docs/reports/queue-stage7.md`.
- 2026-12-07. The user confirmed the existing defaults and requested Phase 5 with Windows SQL-08.
