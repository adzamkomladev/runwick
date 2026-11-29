# Stage 4 safety checks, full run (codex/stage4-drain @ 417363f)

Run date: 2026-11-28. Commit `417363f` ("Merge S1/S2: SQLite one payload read per claim page and claim straight to running (switch, off by default)"). Built with `dotnet build Runwick.slnx -c Release`: **Build succeeded, 0 warnings, 0 errors**. Checks were run **one command at a time**, all through `eng/bench-compare/stage4-safety.py`, which holds `/tmp/runwick-bench.lock`. No product code was changed and nothing was committed.

**Matrix.** 3 stores x 2 settings x 5 checks = 30 initial runs, plus 2 repeats of every failed or visibly flaky check (14 extra runs; 44 total). Default slots 16 (cancel: 4). Stores: `bench-redis` 127.0.0.1:56392, `bench-pg` 127.0.0.1:55499, SQLite file under each run's `--out` directory. Both store containers already existed; none was started. Settings: off = defaults; redis/postgres fast = `--claim-ahead 32 --claims-in-flight 2 --buffered-finish`; sqlite fast = `--claim-ahead 16 --buffered-finish`. Cancel on the fast set was run with `--strict-start`; it passed, so the without-strict variant was not needed.

## Verdict matrix (all runs of each cell)

| Store | Set | kill-worker | cancel | two-workers | mixed | steady |
|---|---|---|---|---|---|---|
| redis | off | PASS | PASS | **FAIL** (1/3 pass) | PASS | PASS |
| redis | fast | PASS | PASS | **FAIL** (1/3 pass) | PASS | PASS |
| postgres | off | PASS | PASS | PASS | PASS | **FAIL** (0/3 pass) |
| postgres | fast | PASS | PASS | PASS | PASS | **FAIL** (0/3 pass) |
| sqlite | off | PASS | PASS | PASS | PASS | **FAIL** (1/3 pass) |
| sqlite | fast | PASS | PASS | **FAIL** (2/3 pass) | PASS | **FAIL** (2/3 pass) |

`PASS (n/n)` means the check passed on every run after repeats. Any cell with a failure is a FAIL for this sweep even if a later repeat passed; the per-run detail below shows which runs passed. A cell with one run had no failure or visible flake to repeat.

## Per-run detail

`Run` is initial then repeats in chronological order. `Wall s` is the wall-clock duration of that whole harness invocation (setup + children + teardown), measured around the command. `Load 1/5/15m` is `/proc/loadavg` at the start of that invocation. Key numbers are the values the harness printed or wrote in its JSON row.

| Store | Set | Check | Run | Verdict | Key numbers | Wall s | Load 1/5/15m |
|---|---|---|---|---|---|---|---|
| redis | off | kill-worker | initial | PASS | accepted 20000/20000; confirmed@kill 10056; dup handler calls 0 (jobs run twice 0); unexplained 0; store-unexplained 0; dups w/o snapshot history 0; lost 0; unfinished 0; kill→drained 75.6 s | 93 | 3.72/3.86/4.52 |
| redis | off | cancel | initial | PASS | targeted/accepted 12/12; waiting-locally accepted 0; tokens fired 4; ack→token p50 12940 / p99 15031 ms; started-after-cancel 0; succeeded-after-cancel 0; unfinished 0 | 18 | 3.19/3.65/4.37 |
| redis | off | two-workers | initial | PASS | pickups [10140, 9860]; share 50.7%/49.3%; max gap 1284/805 ms; starved False; inconclusive False; window 50.3 s; unfinished [0, 0] | 1004 | 2.99/3.58/4.33 |
| redis | off | two-workers | rep1 | **FAIL** | pickups [10279, 9721]; share 51.4%/48.6%; max gap 872/1221 ms; starved False; inconclusive False; window 45.69 s; unfinished [None, 0] | 1019 | 1.09/3.71/6.20 |
| redis | off | two-workers | rep2 | **FAIL** | pickups [10016, 9984]; share 50.1%/49.9%; max gap 862/825 ms; starved False; inconclusive False; window 39.59 s; unfinished [None, 0] | 1020 | 1.88/1.66/3.11 |
| redis | off | mixed | initial | PASS | accepted 6000; slow accepted 600; misses 0; short pickup p99 65 ms; slow pickup p99 59 ms | 63 | 1.20/2.37/3.09 |
| redis | off | steady | initial | PASS | 100/s acc 6000 win 5997 (99.95%) p50 26 p99 78 ms miss 0 refused 0; 500/s acc 28916 win 28889 (99.91%) p50 23 p99 2529 ms miss 0 refused 1075; unfinished [0, 0] | 130 | 1.39/2.18/2.97 |
| redis | fast | kill-worker | initial | PASS | accepted 20000/20000; confirmed@kill 10003; dup handler calls 25 (jobs run twice 25); unexplained 0; store-unexplained 0; dups w/o snapshot history 0; lost 0; unfinished 0; kill→drained 83.4 s | 98 | 2.48/2.23/2.88 |
| redis | fast | cancel | initial | PASS | targeted/accepted 44/44; waiting-locally accepted 32; tokens fired 4; ack→token p50 11851 / p99 17639 ms; started-after-cancel 0; succeeded-after-cancel 0; unfinished 0; strict-start | 20 | 1.80/2.11/2.77 |
| redis | fast | two-workers | initial | **FAIL** | pickups [9999, 10001]; share 49.9%/50.1%; max gap 3599/4297 ms; starved False; inconclusive False; window 75.4 s; unfinished [None, 0] | 1014 | 1.58/2.03/2.73 |
| redis | fast | two-workers | rep1 | PASS | pickups [9037, 10963]; share 45.4%/54.6%; max gap 3465/2700 ms; starved False; inconclusive False; window 68.94 s; unfinished [0, 0] | 169 | 3.75/3.61/3.83 |
| redis | fast | two-workers | rep2 | **FAIL** | pickups [9817, 10183]; share 49.1%/50.9%; max gap 3787/3585 ms; starved False; inconclusive False; window 91.31 s; unfinished [None, 0] | 1025 | 4.37/4.03/3.96 |
| redis | fast | mixed | initial | PASS | accepted 6000; slow accepted 600; misses 0; short pickup p99 145 ms; slow pickup p99 151 ms | 63 | 1.52/1.65/1.99 |
| redis | fast | steady | initial | PASS | 100/s acc 6000 win 5994 (99.90%) p50 30 p99 100 ms miss 0 refused 0; 500/s acc 29978 win 29947 (99.90%) p50 36 p99 159 ms miss 0 refused 0; unfinished [0, 0] | 130 | 1.41/1.62/1.96 |
| postgres | off | kill-worker | initial | PASS | accepted 20000/20000; confirmed@kill 10039; dup handler calls 16 (jobs run twice 16); unexplained 0; store-unexplained 0; dups w/o snapshot history 0; lost 0; unfinished 0; kill→drained 95.2 s | 124 | 2.42/1.95/2.04 |
| postgres | off | cancel | initial | PASS | targeted/accepted 12/12; waiting-locally accepted 0; tokens fired 4; ack→token p50 14465 / p99 16733 ms; started-after-cancel 0; succeeded-after-cancel 0; unfinished 0 | 22 | 2.53/2.15/2.10 |
| postgres | off | two-workers | initial | PASS | pickups [10116, 9884]; share 50.5%/49.5%; max gap 355/324 ms; starved False; inconclusive False; window 22.56 s; unfinished [0, 0] | 168 | 2.26/2.12/2.09 |
| postgres | off | mixed | initial | PASS | accepted 6000; slow accepted 600; misses 0; short pickup p99 167 ms; slow pickup p99 130 ms | 64 | 2.86/2.68/2.33 |
| postgres | off | steady | initial | **FAIL** | 100/s acc 6000 win 5996 (99.93%) p50 27 p99 439 ms miss 0 refused 0; 500/s acc 29966 win 19061 (63.61%) p50 18645 p99 22997 ms miss 0 refused 34; unfinished [0, 0] | 151 | 3.28/2.86/2.42 |
| postgres | off | steady | rep1 | **FAIL** | 100/s acc 6000 win 5997 (99.95%) p50 33 p99 679 ms miss 0 refused 0; 500/s acc 29948 win 16892 (56.40%) p50 23491 p99 26160 ms miss 0 refused 51; unfinished [0, 0] | 151 | 3.74/4.16/4.18 |
| postgres | off | steady | rep2 | **FAIL** | 100/s acc 6000 win 5993 (99.88%) p50 26 p99 351 ms miss 0 refused 0; 500/s acc 29966 win 16789 (56.03%) p50 25049 p99 28176 ms miss 0 refused 34; unfinished [0, 0] | 154 | 13.62/8.00/5.60 |
| postgres | fast | kill-worker | initial | PASS | accepted 20000/20000; confirmed@kill 10006; dup handler calls 48 (jobs run twice 48); unexplained 0; store-unexplained 0; dups w/o snapshot history 0; lost 0; unfinished 0; kill→drained 90.2 s | 141 | 7.09/5.23/3.42 |
| postgres | fast | cancel | initial | PASS | targeted/accepted 44/44; waiting-locally accepted 32; tokens fired 4; ack→token p50 13651 / p99 15536 ms; started-after-cancel 0; succeeded-after-cancel 0; unfinished 0; strict-start | 22 | 4.08/4.57/3.42 |
| postgres | fast | two-workers | initial | PASS | pickups [10149, 9851]; share 50.7%/49.2%; max gap 274/395 ms; starved False; inconclusive False; window 23.71 s; unfinished [0, 0] | 198 | 3.34/4.36/3.38 |
| postgres | fast | mixed | initial | PASS | accepted 6000; slow accepted 600; misses 0; short pickup p99 193 ms; slow pickup p99 203 ms | 63 | 3.15/4.13/3.50 |
| postgres | fast | steady | initial | **FAIL** | 100/s acc 6000 win 5988 (99.80%) p50 49 p99 271 ms miss 0 refused 0; 500/s acc 29950 win 19829 (66.21%) p50 4544 p99 20022 ms miss 0 refused 49; unfinished [0, 0] | 135 | 3.50/4.08/3.53 |
| postgres | fast | steady | rep1 | **FAIL** | 100/s acc 6000 win 5994 (99.90%) p50 48 p99 130 ms miss 0 refused 0; 500/s acc 29959 win 21186 (70.72%) p50 3277 p99 17378 ms miss 0 refused 22; unfinished [0, 0] | 133 | 12.86/10.11/6.75 |
| postgres | fast | steady | rep2 | **FAIL** | 100/s acc 6000 win 5990 (99.83%) p50 46 p99 218 ms miss 0 refused 0; 500/s acc 29890 win 19325 (64.65%) p50 7648 p99 20943 ms miss 0 refused 110; unfinished [0, 0] | 134 | 22.55/13.70/8.43 |
| sqlite | off | kill-worker | initial | PASS | accepted 20000/20000; confirmed@kill 10009; dup handler calls 19 (jobs run twice 19); unexplained 0; store-unexplained 0; dups w/o snapshot history 0; lost 0; unfinished 0; kill→drained 71.1 s | 109 | 17.17/8.36/5.11 |
| sqlite | off | cancel | initial | PASS | targeted/accepted 12/12; waiting-locally accepted 0; tokens fired 4; ack→token p50 12475 / p99 16723 ms; started-after-cancel 0; succeeded-after-cancel 0; unfinished 0 | 19 | 3.81/6.33/4.75 |
| sqlite | off | two-workers | initial | PASS | pickups [5366, 14634]; share 26.9%/73.2%; max gap 7803/8676 ms; starved False; inconclusive False; window 50.08 s; unfinished [0, 0] | 81 | 2.79/5.94/4.65 |
| sqlite | off | mixed | initial | PASS | accepted 6000; slow accepted 600; misses 0; short pickup p99 275 ms; slow pickup p99 273 ms | 62 | 2.50/5.04/4.44 |
| sqlite | off | steady | initial | **FAIL** | 100/s acc 6000 win 5999 (99.98%) p50 27 p99 184 ms miss 0 refused 0; 500/s acc 17656 win 13098 (74.18%) p50 10435 p99 14336 ms miss 0 refused 12343; unfinished [0, 0] | 132 | 3.09/4.69/4.36 |
| sqlite | off | steady | rep1 | PASS | 100/s acc 6000 win 5994 (99.90%) p50 26 p99 150 ms miss 0 refused 0; 500/s acc 16604 win 16418 (98.88%) p50 3254 p99 4692 ms miss 0 refused 13395; unfinished [0, 0] | 123 | 26.51/16.93/10.21 |
| sqlite | off | steady | rep2 | **FAIL** | 100/s acc 6000 win 5964 (99.40%) p50 34 p99 257 ms miss 0 refused 0; 500/s acc 16808 win 12399 (73.77%) p50 14223 p99 19429 ms miss 0 refused 13190; unfinished [0, 0] | 136 | 6.58/12.67/9.50 |
| sqlite | fast | kill-worker | initial | PASS | accepted 20000/20000; confirmed@kill 10004; dup handler calls 32 (jobs run twice 32); unexplained 0; store-unexplained 0; dups w/o snapshot history 0; lost 0; unfinished 0; kill→drained 70.8 s | 113 | 2.76/3.95/4.12 |
| sqlite | fast | cancel | initial | PASS | targeted/accepted 28/28; waiting-locally accepted 16; tokens fired 4; ack→token p50 15506 / p99 17125 ms; started-after-cancel 0; succeeded-after-cancel 0; unfinished 0; strict-start | 20 | 1.28/3.16/3.82 |
| sqlite | fast | two-workers | initial | **FAIL** | pickups [17026, 2974]; share 85.1%/14.9%; max gap 4104/10703 ms; starved True; inconclusive False; window 57.86 s; unfinished [0, 0] | 87 | 1.21/3.02/3.76 |
| sqlite | fast | two-workers | rep1 | PASS | pickups [7314, 12686]; share 36.6%/63.4%; max gap 12291/6636 ms; starved False; inconclusive False; window 51.84 s; unfinished [0, 0] | 78 | 4.79/9.43/8.72 |
| sqlite | fast | two-workers | rep2 | PASS | pickups [11142, 8858]; share 55.6%/44.4%; max gap 9298/11856 ms; starved False; inconclusive False; window 78.43 s; unfinished [0, 0] | 106 | 3.23/7.82/8.21 |
| sqlite | fast | mixed | initial | PASS | accepted 6000; slow accepted 600; misses 0; short pickup p99 168 ms; slow pickup p99 167 ms | 62 | 3.52/3.36/3.81 |
| sqlite | fast | steady | initial | **FAIL** | 100/s acc 6000 win 5989 (99.82%) p50 27 p99 231 ms miss 0 refused 0; 500/s acc 16437 win 15584 (94.81%) p50 4103 p99 8310 ms miss 0 refused 13563; unfinished [0, 0] | 124 | 3.74/3.48/3.82 |
| sqlite | fast | steady | rep1 | PASS | 100/s acc 5999 win 5995 (99.93%) p50 39 p99 205 ms miss 0 refused 0; 500/s acc 14723 win 14139 (96.03%) p50 5005 p99 9358 ms miss 0 refused 15277; unfinished [0, 0] | 124 | 5.31/7.13/7.91 |
| sqlite | fast | steady | rep2 | PASS | 100/s acc 6000 win 5995 (99.92%) p50 31 p99 209 ms miss 0 refused 0; 500/s acc 16795 win 15977 (95.13%) p50 2703 p99 6959 ms miss 0 refused 13205; unfinished [0, 0] | 123 | 3.11/5.54/7.21 |

Renew p99 vs lease margin is **not reported by this harness**: `stage4-safety.py` has no renewal/lease option or output field; renewal p99 and lease margin are Stage 2 A/B columns, not Stage 4 safety-row columns. No row above therefore contains a renew p99 or a lease margin, so that requested comparison is n/a for this sweep. (The cancel ack→token latency is the only lease-adjacent number the safety harness prints; it remained 12–18 s at p99, but it is not a lease-renewal measurement and should not be read as one.)

## Failures, quoted verbatim

Each block quotes the exact table line the harness printed for that run (including the appended child-failure text), then the evidence path. The JSON row is the authoritative record; the run directory holds child logs, ledgers and job reports.

### redis / fast / two-workers / initial (20261128174740-426fcd)

```text
redis-fast               False [9999, 10001]          [0.4987, 0.5013]       [3599, 4297]           false                  false                   worker-1: timed out; worker-1: no result
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-fast-20261128174740-426fcd.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-fast-20261128174740-426fcd/`.

### postgres / off / steady / initial (20261128181436-ee5ae6)

```text
postgres-off             False 100/s acc 6000 win 5996 p50 27 p99 439; 500/s acc 29966 win 19061 p50 18645 p99 22997  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-off-20261128181436-ee5ae6.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-off-20261128181436-ee5ae6/`.

### postgres / fast / steady / initial (20261128182426-bf3ad4)

```text
postgres-fast            False 100/s acc 6000 win 5988 p50 49 p99 271; 500/s acc 29950 win 19829 p50 4544 p99 20022  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-fast-20261128182426-bf3ad4.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-fast-20261128182426-bf3ad4/`.

### sqlite / off / steady / initial (20261128183123-f7ab61)

```text
sqlite-off               False 100/s acc 6000 win 5999 p50 27 p99 184; 500/s acc 17656 win 13098 p50 10435 p99 14336  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-sqlite-sqlite-off-20261128183123-f7ab61.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-sqlite-sqlite-off-20261128183123-f7ab61/`.

### sqlite / fast / two-workers / initial (20261128183556-81ea9f)

```text
sqlite-fast              False [17026, 2974]          [0.8512, 0.1488]       [4104, 10703]          true                   false                   
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-sqlite-sqlite-fast-20261128183556-81ea9f.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-sqlite-sqlite-fast-20261128183556-81ea9f/`.

### sqlite / fast / steady / initial (20261128183830-d8bb49)

```text
sqlite-fast              False 100/s acc 6000 win 5989 p50 27 p99 231; 500/s acc 16437 win 15584 p50 4103 p99 8310  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-sqlite-sqlite-fast-20261128183830-d8bb49.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-sqlite-sqlite-fast-20261128183830-d8bb49/`.

### redis / fast / two-workers / rep2 (20261128184328-b16b8a)

```text
redis-fast               False [9817, 10183]          [0.4908, 0.5092]       [3787, 3585]           false                  false                   worker-1: timed out; worker-1: no result
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-fast-20261128184328-b16b8a.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-fast-20261128184328-b16b8a/`.

### postgres / off / steady / rep1 (20261128190117-96de90)

```text
postgres-off             False 100/s acc 6000 win 5997 p50 33 p99 679; 500/s acc 29948 win 16892 p50 23491 p99 26160  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-off-20261128190117-96de90.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-off-20261128190117-96de90/`.

### postgres / off / steady / rep2 (20261128190350-a57888)

```text
postgres-off             False 100/s acc 6000 win 5993 p50 26 p99 351; 500/s acc 29966 win 16789 p50 25049 p99 28176  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-off-20261128190350-a57888.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-off-20261128190350-a57888/`.

### postgres / fast / steady / rep1 (20261128190627-c7bdcb)

```text
postgres-fast            False 100/s acc 6000 win 5994 p50 48 p99 130; 500/s acc 29959 win 21186 p50 3277 p99 17378  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-fast-20261128190627-c7bdcb.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-fast-20261128190627-c7bdcb/`.

### postgres / fast / steady / rep2 (20261128190842-08d19d)

```text
postgres-fast            False 100/s acc 6000 win 5990 p50 46 p99 218; 500/s acc 29890 win 19325 p50 7648 p99 20943  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-fast-20261128190842-08d19d.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-postgres-postgres-fast-20261128190842-08d19d/`.

### sqlite / off / steady / rep2 (20261128191303-e494c0)

```text
sqlite-off               False 100/s acc 6000 win 5964 p50 34 p99 257; 500/s acc 16808 win 12399 p50 14223 p99 19429  
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-sqlite-sqlite-off-20261128191303-e494c0.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-steady-sqlite-sqlite-off-20261128191303-e494c0/`.

### redis / off / two-workers / rep1 (20261128192346-d87c1d)

```text
redis-off                False [10279, 9721]          [0.514, 0.486]         [872, 1221]            false                  false                   worker-1: timed out; worker-1: no result
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-off-20261128192346-d87c1d.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-off-20261128192346-d87c1d/`.

### redis / off / two-workers / rep2 (20261128194047-825b6d)

```text
redis-off                False [10016, 9984]          [0.5007, 0.4993]       [862, 825]             false                  false                   worker-1: timed out; worker-1: no result
```
Evidence: `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-off-20261128194047-825b6d.json`; run directory `/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/safety-full/safety-two-workers-redis-redis-off-20261128194047-825b6d/`.

## What the numbers say

- **Crash safety (kill-worker).** All six store/settings cells passed. Every accepted ID reached `succeeded`; `lostJobs` and `storeUnfinished` were 0 everywhere. Duplicate handler calls were 0 on redis-off, 25 on redis-fast, 16 on postgres-off, 48 on postgres-fast, 19 on sqlite-off and 32 on sqlite-fast. In every cell, `unexplainedDuplicates`, `storeUnexplainedDuplicates` and `duplicatesWithoutSnapshotHistory` were 0: every rerun was worker 1 once, worker 2 once, with no stored finish in the snapshot taken before worker 2 started.

- **Cancel.** Every cell passed, including `--strict-start` on the three fast cells. All targets were accepted (12/12 with defaults, 44/44 for redis/postgres fast, 28/28 for sqlite fast). Running-job tokens fired (4 in every cell) with ack→token p99 15.0–17.6 s for the off/fast defaults; claim-ahead cells also had accepted cancels on locally waiting jobs (32 for redis/postgres fast, 16 for sqlite fast). `startedAfterCancelRequested`, `handlerStartedAfterAck` and `succeededAfterCancel` were 0 everywhere, and no state was missing.

- **Two workers.** Postgres was balanced in both settings (shares 50.6/49.5 and 50.8/49.3, gaps ≤ 395 ms). SQLite-off passed at 26.9/73.2 but with long gaps (7.8/8.7 s); SQLite-fast produced one genuine starvation failure (85.1/14.9, gaps 4.1/10.7 s) and then passed twice (36.6/63.4 and 55.7/44.4, gaps 6.6–12.3 s). Redis is the serious flake: only 1 of 6 redis two-worker runs (redis-fast rep1) observed the store drain and exited normally (109–115 s); the other 5 ran to their 900 s `--seconds` cap. Four of those exceeded the harness's 960 s child timeout and were recorded as FAIL; in all four the reported shares were still ~50/50, so the failure is a child timeout, not starvation. The first redis-off run 'passed' only because both workers finally exited at 941 s; its window was 50.3 s. In the 5 non-draining runs both workers wrote their stop markers at ~930–958 s, long after the store's last reservation (40–91 s in). Worker logs show `Store unavailable for role producer: OperationCanceledException`/`TaskCanceledException` in both workers in exactly those 5 runs; the one normal run had no such line. This looks like a `--until-store-drained` count-read/health flake on Redis, not lost work: the store's outcome was 20,000 succeeded, 0 unfinished in the failing runs, and the ledgers show all jobs finishing.

- **Mixed.** All six cells passed: 6,000 accepted, 600 slow, 0 misses. Short-job pickup p99 was 65 ms (redis-off) to 275 ms (sqlite-off); slow-job p99 59–273 ms. No cell lost or failed to start a slow job.

- **Steady (100 and 500 jobs/s, 60 s each).** 100/s passed in every run of every cell (99.40–99.95% finished in window; pickup p99 78–679 ms). **Every steady failure is at 500/s.** Postgres failed all 3 runs in both settings: finished-in-window 56.0–70.7% (pickup p50 4.5–25.0 s, p99 17.4–28.2 s), with 22–110 dispatches refused. SQLite-off failed 2 of 3 (74.2% and 73.8%; one run passed at 98.9%) with 12.3–13.4k dispatches refused at the 500/s offer rate; SQLite-fast failed 1 of 3 (94.81%, just under the 95% bar; two repeats passed at 96.0% and 95.1%) with 13.2–15.3k refused. Redis passed both settings at 500/s (99.91% and 99.90%; redis-off accepted 28,916 of 30,000 with 1,075 refused and still finished 99.91% of what it accepted). So the 500/s bar is a capacity/offer-refusal limit on Postgres and SQLite, not a crash-consistency failure: no steady run lost an accepted job (`storeUnfinished` 0 in every steady row).

- **Load at start.** Load1 at command start ranged from 1.09 to 26.51 across the 44 invocations (the high values are during the late repeats, when the host was busier). Failures are not cleanly explained by it: postgres-off steady failed at load1 3.28, 3.74 and 13.62; sqlite-off steady passed at load1 26.51 and failed at 3.09 and 6.58. The durations and load values are in the per-run table so the environment is auditable.

## Bottom line

The safety properties this sweep is for held: across 44 runs there were no lost accepted jobs, no unexplained or store-unexplained duplicate handler calls, no cancel that settled as succeeded, no handler start after a cancel was requested (including under `--strict-start`), and no missing final state. The fast settings are therefore not disqualified on crash/cancel correctness, and the kill snapshot rule kept working at claim-ahead 32. What did fail is the steady 500 jobs/s bar on Postgres (every run, both settings, only 56–71% finished in window) and on SQLite (2/3 off, 1/3 fast, 74–95%), while 100 jobs/s passed everywhere; those rows are throughput/refusal limits under the harness's 16 slots, not consistency failures. The other blocker is the Redis two-workers harness itself: 5 of 6 runs never observed the drain (4 exceeded the 960 s child timeout), so the check reports FAIL with `worker-1: timed out; worker-1: no result` even though the workers were balanced and the store finished all 20,000 jobs. SQLite-fast also produced one real starvation row (14.9% share, 10.7 s gap), which passed twice on repeat and needs watching. Overall: crash and cancel behaviour is clean for the fast profiles on all three stores, but Postgres/SQLite are not safe to recommend at 500 jobs/s on this evidence, and the Redis `--until-store-drained` flake must be fixed before the two-worker check can distinguish a real Redis regression from harness noise.
