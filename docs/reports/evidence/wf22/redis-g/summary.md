# WF22 G on redis (screen)

Commit 63a98ca783, host vmi3696848 (8 cores), SDK 10.0.403, 3 rounds, started 2026-12-14T03:48:51Z.

## overload (baseline g)

| arm | runs | ok | safety | load1 | recovery after overload s | recovery after kill s | accepted | completed | refused | offer->done p99 | oldest ready age max s | paired ratio (median, spread) |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| g | 3 | 3 | 3/3 | 3.87 | — | — | 32540 | 32540 | 0 | 143482 | 178.199 | baseline |

Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.
