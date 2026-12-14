# WF22 F on postgres (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T21:10:48Z.

## viewers (baseline alone)

| arm | runs | ok | safety | load1 | completions/s | list p95 ms | list p99 ms | detail p95 ms | detail p99 ms | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|
| alone | 3 | 3 | 3/3 | 5.14 | 28 | — | — | — | — | baseline |
| viewers | 3 | 3 | 3/3 | 4.38 | 27 | 320.901 | 620.568 | 304.069 | 526.483 | 0.964 (0.902..0.996, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
