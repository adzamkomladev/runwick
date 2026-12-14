# WF22 C on sqlite (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T11:39:24Z.

## steady-r200-body0 (baseline job)

| arm | runs | ok | safety | load1 | completions/s | offer->done p50 | offer->done p95 | offer->done p99 | refused | unknown | done in window % | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 4.59 | 188 | 127.539 | 488.409 | 758.92 | 3541 | 0 | 94.367 | baseline |
| wf | 3 | 3 | 3/3 | 4.95 | 80.7 | 28112.1 | 37569.5 | 41327.9 | 0 | 0 | 35.19 | 0.429 (0.322..0.461, n=3) |

## steady-r200-body10 (baseline job)

| arm | runs | ok | safety | load1 | completions/s | offer->done p50 | offer->done p95 | offer->done p99 | refused | unknown | done in window % | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 3.83 | 189.1 | 136.191 | 529.81 | 768.913 | 3251 | 0 | 94.308 | baseline |
| wf | 3 | 3 | 3/3 | 3.33 | 78.3 | 28255 | 38339.7 | 47225.2 | 0 | 0 | 34.798 | 0.461 (0.414..0.465, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
