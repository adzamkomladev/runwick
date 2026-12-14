# WF22 E on sqlite (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T14:02:03Z.

## resume (baseline k1)

| arm | runs | ok | safety | load1 | cold resume p99 ms | cold p50 | warm resume p99 ms | warm p50 | bytes decoded p99 | PG tx/resume | Redis cmds/resume | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| k1 | 3 | 3 | 3/3 | 4.09 | 1795.94 | 1745.21 | 327.004 | 166.104 | 1092 | — | — | baseline |
| k10 | 3 | 3 | 3/3 | 2.57 | 504.495 | 176.926 | 569.851 | 196.351 | 1300 | — | — | 0.888 (0.281..0.972, n=3) |
| k100 | 3 | 3 | 3/3 | 3.07 | 814.855 | 718.575 | 281.904 | 189.997 | 2080 | — | — | 0.421 (0.130..3.577, n=3) |
| k1000 | 3 | 0 | 0/3 | 3.48 | 711.768 | 463.974 | 614.135 | 507.314 | 2080 | — | — | 0.973 (0.368..1.788, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
