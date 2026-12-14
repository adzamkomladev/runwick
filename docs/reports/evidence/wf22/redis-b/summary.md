# WF22 B on redis (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T23:42:36Z.

## drain (baseline job)

| arm | runs | ok | safety | load1 | completions/s | committed steps/s | checkpoint p99 ms | PG tx/step | Redis cmds/step | checkpoints/step | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 4.58 | 580.7 | 0 | — | — | 13.729 | — | baseline |
| wf1 | 3 | 3 | 3/3 | 4.06 | 52.8 | 52.8 | 243.151 | — | 113.074 | 1 | 0.091 (0.084..0.104, n=3) |
| wf10 | 3 | 3 | 3/3 | 4.19 | 19.5 | 194.8 | 203.391 | — | 26.506 | 1 | 0.349 (0.235..0.385, n=3) |
| wf100 | 3 | 3 | 3/3 | 4.39 | 2.5 | 248.1 | 208.191 | — | 18.527 | 1 | 0.479 (0.416..0.490, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
