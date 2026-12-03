# Throttled tenant next to ordinary load (Stage 6, step 4)

`run.sh` runs 100 jobs/s of ordinary load for 60 s on each store, alone and next to a throttled tenant: 20,000 queued jobs of a type limited
to 5 per 10 s, on their own queue. Results are in `results/`.

| Store | Load p99 alone | Load p99 with tenant | Tenant jobs finished (limit: 5 per 10 s) |
|---|---|---|---|
| PostgreSQL | 358 ms | 433 ms | 40 |
| Redis | 218 ms | 177 ms | 35 |
| SQLite | 1499 ms (one stall) | 318 ms | 40 |

All 6000 load jobs finished in every run except SQLite alone (5936 at the report; one stall). The tenant finished 35 to 40 jobs over about 70 s, which fits 5 per 10 s windows but is one cumulative count, not a per-window check.
Its 20,000-job backlog did not visibly slow the ordinary load: PostgreSQL p99 rose 21% (358 to 433 ms) and Redis and SQLite fell, with one run per arm
and no estimate of the baseline spread, so this is a smoke result, not a measured bound. The SQLite "alone" run also lost 64 offers to `local_capacity_exceeded`.
