# Stage 7 progress log (Codex)

Update this after every step. Guide: `docs/plans/queue-throughput-stage-7-handoff.md`.

## Current

- **Phase / step:** Phase 5 final qualification. The user confirmed the existing worker defaults for all three stores.
- **Last result:** Windows SQL-08 and both Windows smokes passed. SQLite and Redis passed G-4 after the Windows result and a REDIS-01 fixture fix. PostgreSQL opt-in stress reproduced an Npgsql DataRow error. The DASH-07 WebKit check ran and reported two CSP style attribute violations.
- **Next step:** Isolate the PostgreSQL protocol and WebKit failures before selecting the final candidate. DeepSeek V4.1 Flash through OpenCode has queued the steady worker-kill checks, G-2 workloads and SP-029, including the 24-hour soak. The workloads start after the candidate and Linux test run are ready.
- **Waiting for the user:** Nothing.
- **Updated:** 2026-12-07 20:06 UTC.

## Log

- 2026-12-07. The user marked PostgreSQL and Redis complete and requested Phase 3. The Phase 2b Redis thread-hop investigation is outside this turn.
- 2026-12-07. Gate R1 closed with the Redis performance gap documented in `docs/reports/queue-stage7.md`.
- 2026-12-07. The user accepted the measured SQLite limits and directed work to Phase 4.
- 2026-12-07. Completed the Phase 4 matrix and extended qualification. The results and decision are in `docs/reports/queue-stage7.md`.
- 2026-12-07. The user confirmed the existing defaults and requested Phase 5 with Windows SQL-08.
- 2026-12-07. Saved final SQLite benchmark rounds. Windows found separate portability issues in RID-specific restore, dashboard path comparison and temporary SQLite cleanup after installing from packages. Fixes are on the qualification branch.
