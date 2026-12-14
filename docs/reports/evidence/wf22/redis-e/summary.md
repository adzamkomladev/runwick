# WF22 E on redis (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-14T02:56:44Z.

## resume (baseline k1)

| arm | runs | ok | safety | load1 | cold resume p99 ms | cold p50 | warm resume p99 ms | warm p50 | bytes decoded p99 | PG tx/resume | Redis cmds/resume | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| k1 | 3 | 3 | 3/3 | 3.41 | 2810.84 | 1947.47 | 3819.85 | 2497.13 | 1092 | — | 165.8 | baseline |
| k10 | 3 | 3 | 3/3 | 3.48 | 2708.09 | 2001.88 | 2831.38 | 2057.4 | 1300 | — | 174.6 | 0.988 (0.594..1.132, n=3) |
| k100 | 3 | 3 | 3/3 | 3.52 | 2031.99 | 1519.34 | 2367.82 | 1712.72 | 2080 | — | 300.9 | 0.849 (0.444..0.964, n=3) |
| k1000 | 3 | 0 | 0/3 | 3.93 | 2651.35 | 2012.92 | 2251.11 | 1688.98 | 2080 | — | 1545.2 | 0.676 (0.602..1.001, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
