# WF22 A on postgres (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T14:49:35Z.

## drain-s16 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 4.47 | 630.8 | — | 0 | baseline |
| unreg | 3 | 3 | 3/3 | 4.61 | 691.8 | — | 0 | 1.097 (0.977..1.260, n=3) |
| idle | 3 | 3 | 3/3 | 4.54 | 652.7 | — | 0 | 0.930 (0.923..1.190, n=3) |

## drain-s64 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 4.25 | 1660.7 | — | 0 | baseline |
| unreg | 3 | 3 | 3/3 | 4.31 | 1458.1 | — | 0 | 0.890 (0.878..0.984, n=3) |
| idle | 3 | 3 | 3/3 | 4.33 | 1449 | — | 0 | 0.978 (0.829..1.073, n=3) |

## steady-r200 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 4.39 | 199.3 | 834.86 | 34 | baseline |
| unreg | 3 | 3 | 3/3 | 4.56 | 199.9 | 369.87 | 0 | 1.003 (0.999..1.009, n=3) |
| idle | 3 | 3 | 3/3 | 4.20 | 199.9 | 325.97 | 0 | 1.003 (0.999..1.009, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
