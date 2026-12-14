# WF22 D on sqlite (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T12:42:51Z.

## parked (baseline p1000)

| arm | runs | ok | safety | load1 | wake->ready p99 ms | wake->ready p50 | wake->ready p95 | due->resume p99 | signal->resume p99 | seed s | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| p1000 | 3 | 3 | 3/3 | 2.13 | 677 | 340 | 609 | 682.302 | 1680.82 | 12.99 | baseline |
| p100000 | 3 | 0 | 3/3 | 1.40 | 657 | 321 | 573 | 664.591 | 1667.93 | 1521.89 | 1.298 (0.829..1.415, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
