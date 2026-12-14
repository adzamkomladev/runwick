# WF22 B on postgres (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-13T15:06:52Z.

## drain (baseline job)

| arm | runs | ok | safety | load1 | completions/s | committed steps/s | checkpoint p99 ms | PG tx/step | Redis cmds/step | checkpoints/step | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| job | 3 | 3 | 3/3 | 4.20 | 610.7 | 0 | — | 0.178 | — | — | baseline |
| wf1 | 3 | 3 | 3/3 | 3.93 | 31.9 | 31.9 | 328.084 | 5.109 | — | 1 | 0.055 (0.041..0.056, n=3) |
| wf10 | 3 | 3 | 3/3 | 4.83 | 11.5 | 114.9 | 253.534 | 1.464 | — | 1 | 0.188 (0.171..0.188, n=3) |
| wf100 | 3 | 3 | 3/3 | 4.05 | 1.5 | 147.5 | 290.285 | 1.153 | — | 1 | 0.242 (0.204..0.284, n=3) |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
