# WF22 F on redis (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-14T03:05:03Z.

## viewers (baseline alone)

| arm | runs | ok | safety | load1 | completions/s | list p95 ms | list p99 ms | detail p95 ms | detail p99 ms | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|
| alone | 3 | 3 | 3/3 | 4.10 | 62.1 | — | — | — | — | baseline |
| viewers | 3 | 3 | 3/3 | 3.36 | 57 | 219.225 | 414.426 | 104.535 | 179.426 | 0.889 (0.882..1.012, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
