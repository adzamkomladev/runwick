# WF22 F on sqlite (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T14:05:31Z.

## viewers (baseline alone)

| arm | runs | ok | safety | load1 | completions/s | list p95 ms | list p99 ms | detail p95 ms | detail p99 ms | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|
| alone | 3 | 3 | 3/3 | 2.39 | 155.1 | — | — | — | — | baseline |
| viewers | 3 | 3 | 3/3 | 2.57 | 167.5 | 7.854 | 16.383 | 2.113 | 5.246 | 1.085 (0.825..1.114, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
