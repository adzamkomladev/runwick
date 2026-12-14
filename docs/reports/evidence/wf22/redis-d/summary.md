# WF22 D on redis (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-14T01:37:18Z.

## parked (baseline p1000)

| arm | runs | ok | safety | load1 | wake->ready p99 ms | wake->ready p50 | wake->ready p95 | due->resume p99 | signal->resume p99 | seed s | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| p1000 | 3 | 3 | 3/3 | 3.89 | 2724.27 | 922.666 | 2359.81 | 2883.65 | 2573.97 | 29.12 | baseline |
| p100000 | 3 | 2 | 3/3 | 5.32 | 1935.64 | 843.264 | 1744.36 | 2016.49 | 1959.29 | 2242.86 | 0.738 (0.510..0.967, n=2) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
