# WF22 B on sqlite (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T11:21:14Z.

## drain (baseline job)

| arm | runs | ok | safety | load1 | completions/s | committed steps/s | checkpoint p99 ms | PG tx/step | Redis cmds/step | checkpoints/step | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 5.22 | 697.5 | 0 | — | — | — | — | baseline |
| wf1 | 3 | 3 | 3/3 | 3.34 | 136.1 | 136.1 | 62.312 | — | — | 1 | 0.195 (0.187..0.204, n=3) |
| wf10 | 3 | 3 | 3/3 | 3.43 | 57 | 569.7 | 54.211 | — | — | 1 | 0.817 (0.759..0.829, n=3) |
| wf100 | 3 | 3 | 3/3 | 4.49 | 9.6 | 955 | 35.045 | — | — | 1 | 1.249 (1.213..1.369, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
