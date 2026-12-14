# WF22 D on postgres (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T17:25:18Z.

## parked (baseline p1000)

| arm | runs | ok | safety | load1 | wake->ready p99 ms | wake->ready p50 | wake->ready p95 | due->resume p99 | signal->resume p99 | seed s | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| p1000 | 3 | 3 | 3/3 | 16.72 | 6802.82 | 3514.07 | 6653.78 | 6895.38 | 6546.24 | 79.33 | baseline |
| p100000 | 3 | 0 | 0/3 | 5.33 | — | — | — | 0 | 0 | 3914.99 | — |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
