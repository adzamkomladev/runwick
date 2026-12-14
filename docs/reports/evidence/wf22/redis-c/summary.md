# WF22 C on redis (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-14T00:20:20Z.

## steady-r200-body0 (baseline job)

| arm | runs | ok | safety | load1 | completions/s | offer->done p50 | offer->done p95 | offer->done p99 | refused | unknown | done in window % | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 3.70 | 183 | 198.74 | 529.022 | 774.801 | 5093 | 0 | 91.252 | baseline |
| wf | 3 | 0 | 0/3 | 4.33 | 0.5 | 0 | 0 | 0 | 0 | 0 | 0 | 0.003 (0.002..0.003, n=3) |

## steady-r200-body10 (baseline job)

| arm | runs | ok | safety | load1 | completions/s | offer->done p50 | offer->done p95 | offer->done p99 | refused | unknown | done in window % | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 3.42 | 180.8 | 272.979 | 544.266 | 771.764 | 5700 | 0 | 90.085 | baseline |
| wf | 3 | 0 | 0/3 | 4.07 | 0.8 | 0 | 0 | 0 | 0 | 0 | 0 | 0.004 (0.003..0.017, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
