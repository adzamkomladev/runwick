# WF22 E on postgres (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T20:49:14Z.

## resume (baseline k1)

| arm | runs | ok | safety | load1 | cold resume p99 ms | cold p50 | warm resume p99 ms | warm p50 | bytes decoded p99 | PG tx/resume | Redis cmds/resume | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| k1 | 3 | 3 | 3/3 | 4.87 | 6935.75 | 4919.08 | 7241.03 | 5764.42 | 1092 | 9.21 | — | baseline |
| k10 | 3 | 3 | 3/3 | 5.65 | 8463.08 | 5438.42 | 8120.8 | 6769.29 | 1300 | 9.16 | — | 1.220 (1.057..1.296, n=3) |
| k100 | 3 | 3 | 3/3 | 5.10 | 7625.69 | 4549.99 | 6818.85 | 5123.92 | 2080 | 15.87 | — | 0.980 (0.953..1.122, n=3) |
| k1000 | 3 | 0 | 0/3 | 4.59 | 7569.71 | 6181.68 | 9546.05 | 7787.67 | 2080 | 68.6 | — | 1.007 (0.973..2.144, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
