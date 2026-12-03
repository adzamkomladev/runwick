# Contract suites on the Stage 6 build (2026-12-03)

| Suite | Passed | Failed | Skipped | Time |
|---|---|---|---|---|
| Core | 478 | 0 | 0 | 4 m 17 s |
| SQLite | 84 | 0 | 0 | 1 m 50 s |
| CLI | 21 | 0 | 0 | 34 s |
| Contract (all stores) | 533 | 0 | 0 | 11 m 10 s |
| Contract upgrade only (UPG) | 13 | 0 | 0 | 18 s |
| Outbox | 79 | 0 | 2 | 2 m 3 s |
| AspNetCore | 20 | 0 | 0 | 16 s |
| Dashboard | 57 | 0 | 0 | 34 s |
| PostgreSQL | 432 | 0 | 0 | 10 m 48 s |
| Redis (includes the cluster, Sentinel and HA tests) | 156 | 0 | 0 | 14 m 44 s |

The two skipped Outbox tests are throughput benches that skip themselves. The first batch ran with the test Redis at 127.0.0.1:56379; PostgreSQL ran in its own container.
The workloads of `eng/run-g2.sh` are reported separately (`g2/`).
