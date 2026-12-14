# WF22 A on redis (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T23:23:49Z.

## drain-s16 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 4.64 | 564 | — | 0 | baseline |
| unreg | 3 | 3 | 3/3 | 4.37 | 553.2 | — | 0 | 0.981 (0.929..1.124, n=3) |
| idle | 3 | 3 | 3/3 | 4.10 | 556.5 | — | 0 | 1.018 (0.920..1.097, n=3) |

## drain-s64 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 4.62 | 1119.7 | — | 0 | baseline |
| unreg | 3 | 3 | 3/3 | 4.92 | 1332.7 | — | 0 | 1.177 (1.150..1.190, n=3) |
| idle | 3 | 3 | 3/3 | 4.43 | 1352.5 | — | 0 | 1.208 (1.204..1.228, n=3) |

## steady-r200 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 5.08 | 198.7 | 461.15 | 37 | baseline |
| unreg | 3 | 3 | 3/3 | 4.55 | 199.5 | 358.95 | 13 | 1.004 (0.998..1.010, n=3) |
| idle | 3 | 3 | 3/3 | 4.56 | 193.2 | 950.98 | 404 | 0.977 (0.957..1.001, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
