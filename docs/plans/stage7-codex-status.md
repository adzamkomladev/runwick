# Stage 7 progress log (Codex)

Update this after every step. Guide: `docs/plans/queue-throughput-stage-7-handoff.md`.

## Current

- **Phase / step:** Phase 4, worker defaults. Redis's 500/s steady worker-kill test is running through DeepSeek V4.1 Flash in OpenCode.
- **Last result:** Redis's 100/s run accounted for all 164,910 accepted jobs and all 51 reruns. It exceeded the admission failure ceiling during a host-load spike. The Redis recoverable gate passed. PostgreSQL's first recoverable run accounted for every accepted job and replay but had three explicit refusals.
- **Next step:** Reconcile Redis at 500/s and repeat PostgreSQL under the same settings before deciding the default qualification results.
- **Waiting for the user:** Nothing.
- **Updated:** 2026-12-07 17:54 UTC.

## Log

- 2026-12-07. The user marked PostgreSQL and Redis complete and requested Phase 3. The Phase 2b Redis thread-hop investigation is outside this turn.
- 2026-12-07. Gate R1 closed with the Redis performance gap documented in `docs/reports/queue-stage7.md`.
