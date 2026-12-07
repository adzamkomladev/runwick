# Stage 7 progress log (Codex)

Update this after every step. Guide: `docs/plans/queue-throughput-stage-7-handoff.md`.

## Current

- **Phase / step:** Phase 3 (SQLite). Linux conformance has 162 passing cases, zero failures, and zero registry problems. SQL-08 still needs its separate Windows run.
- **Last result:** Paired CI showed a 1.264× single-caller gain for WAL/NORMAL over WAL/FULL. With the same WAL/NORMAL settings, Wolverine was 2.22× faster for one caller. Runwick led at 16 callers and in the two measured drains.
- **Next step:** Apply the keep rule to the paired queue-signals benchmark, then qualify the selected build with the retained-history soak and steady kills.
- **Waiting for the user:** Nothing.
- **Updated:** 2026-12-07 13:28 UTC.

## Log

- 2026-12-07. The user marked PostgreSQL and Redis complete and requested Phase 3. The Phase 2b Redis thread-hop investigation is outside this turn.
- 2026-12-07. Gate R1 closed with the Redis performance gap documented in `docs/reports/queue-stage7.md`.
