# Stage 7 progress log (Codex)

Update this after every step. Guide: `docs/plans/queue-throughput-stage-7-handoff.md`.

## Current

- **Phase / step:** Phase 4, worker defaults. Redis's fast profile is in the extended steady worker-kill checks through DeepSeek V4.1 Flash in OpenCode.
- **Last result:** Redis passed the recoverable test with 24,004 accepted jobs, 1,186 same-job replays, and zero refusals. PostgreSQL reconciled all 24,000 accepted jobs and 1,202 same-job replays but had three explicit capacity refusals, so the first extended run missed the gate.
- **Next step:** Reconcile both Redis steady runs. Repeat PostgreSQL once under the same settings before deciding whether either finalist qualifies as a default.
- **Waiting for the user:** Nothing.
- **Updated:** 2026-12-07 17:23 UTC.

## Log

- 2026-12-07. The user marked PostgreSQL and Redis complete and requested Phase 3. The Phase 2b Redis thread-hop investigation is outside this turn.
- 2026-12-07. Gate R1 closed with the Redis performance gap documented in `docs/reports/queue-stage7.md`.
