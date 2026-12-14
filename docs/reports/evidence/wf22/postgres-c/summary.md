# WF22 C on postgres (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T16:07:26Z.

## steady-r200-body0 (baseline job)

| arm | runs | ok | safety | load1 | completions/s | offer->done p50 | offer->done p95 | offer->done p99 | refused | unknown | done in window % | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 5.05 | 199.3 | 50.5 | 207.194 | 498.462 | 199 | 0 | 99.796 | baseline |
| wf | 3 | 0 | 0/3 | 4.82 | 0.2 | 0 | 0 | 0 | 0 | 0 | 0 | 0.001 (0.001..0.002, n=3) |

## steady-r200-body10 (baseline job)

| arm | runs | ok | safety | load1 | completions/s | offer->done p50 | offer->done p95 | offer->done p99 | refused | unknown | done in window % | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 5.01 | 199.7 | 60.527 | 171.255 | 585.539 | 78 | 0 | 99.958 | baseline |
| wf | 3 | 0 | 0/3 | 5.44 | 0.2 | 0 | 0 | 0 | 0 | 0 | 0 | 0.001 (0.001..0.002, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
