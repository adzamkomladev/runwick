# WF22 A on sqlite (screen)

Commit 262fe2f81e, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T11:03:34Z.

## drain-s16 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 3.42 | 760.7 | — | 0 | baseline |
| unreg | 3 | 3 | 3/3 | 2.84 | 865.9 | — | 0 | 1.043 (0.972..1.262, n=3) |
| idle | 3 | 3 | 3/3 | 3.35 | 737.4 | — | 0 | 1.002 (0.808..1.037, n=3) |

## drain-s64 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 2.81 | 1242.3 | — | 0 | baseline |
| unreg | 3 | 3 | 3/3 | 3.07 | 1179.4 | — | 0 | 0.874 (0.791..1.144, n=3) |
| idle | 3 | 3 | 3/3 | 2.74 | 862.8 | — | 0 | 0.782 (0.673..1.136, n=3) |

## steady-r200 (baseline control)

| arm | runs | ok | safety | load1 | completions/s | latency p99 ms | failed dispatch | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|
| control | 3 | 3 | 3/3 | 3.43 | 198.1 | 609.07 | 104 | baseline |
| unreg | 3 | 3 | 3/3 | 3.99 | 199.8 | 274.21 | 0 | 1.008 (1.001..1.021, n=3) |
| idle | 3 | 3 | 3/3 | 3.12 | 199.6 | 349.99 | 0 | 1.008 (1.000..1.019, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
