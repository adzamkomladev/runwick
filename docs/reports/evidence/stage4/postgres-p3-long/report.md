# P3 long runs — `pg-usage-at-close` vs `off`, Stage 4 close-out

Benchmarks only. No code changes, no commits. Worktree `/root/work/Spindle-stage4-p3` at
`b2e9d31` (the merged Stage 4 branch). Build: `dotnet build -c Release` — succeeded,
0 warnings, 0 errors. Host: 8 vCPU, 23 GiB RAM. Store: throwaway `postgres:18` container
`bench-pg` on 127.0.0.1:55499 (tmpfs mount `/var/lib/postgresql` for blocks 1–2 and 5,
disk for blocks 3–4).

Both arms always record usage (`--usage` is passed to both); the switch only changes how the
attempt-close `UPDATE` writes it. Worker knobs (`--claim-ahead`, `--claims-in-flight`) are
passed to both arms, so each block isolates the switch.

Protocol honoured:

- Each block was started only when `/proc/loadavg` 1-min ≤ 4 and 5-min ≤ 5 (polled every 30 s);
  start load per block is listed below. Inside the harness, every run also waits for
  `vmstat` CPU idle ≥ 80% (recorded as `cpuIdlePctBefore`; min observed 84%).
- One block at a time; `stage2.py` itself takes `/tmp/runwick-bench.lock` and was not wrapped
  in `flock`.
- Arms alternate order each round (`off,switch` on odd rounds, `switch,off` on even rounds).
- Every run confirmed all jobs, had `returncode=0`, `drainTimedOut=false`,
  `idleGateTimedOut=false`, and `duplicateHandlerCalls=0`.

## Metrics

Per-run JSON fields used (all under the run's `stage4-postgres-*.json`):

| report name | JSON field | meaning |
|---|---|---|
| jobs/s | `jobsPerSec` | timed-drain throughput over `n = 20000` jobs |
| WAL bytes/job | `walBytesPerJob` | WAL delta over the timed drain, divided by jobs |
| wait-for-slot p99 | `localWaitP99Ms` | reserve → handler invocation (`handlerInvoked`), p99 |
| handler-return-to-confirmed p99 | `handlerReturnToConfirmMs.p99` | handler invocation → `finished`/`finishReplayed`, p99 |
| confirmed / duplicates | `confirmed`, `jobs`, `duplicateHandlerCalls` | — |

"Median" is the median across that arm's rounds. "Paired ratio" is switch/off within the same
round, then median (min–max) over rounds. A ratio < 1 means the switch is lower.

---

## Block 1 — tmpfs, 64 slots, 7 rounds (`t64`)

Start load: **2.71 / 3.84** (13:36:46). 14/14 runs valid, 7 pairs.

```
python3 eng/bench-compare/stage2.py worker --store postgres --tmpfs --slots 64 --rounds 7 \
  --n 20000 --fast-path pg-usage-at-close \
  --out /tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/p3long/t64
```

| metric | off median (min–max) | switch median (min–max) | paired ratio median (min–max) | median change |
|---|---|---|---|---|
| jobs/s | 1323.8 (631.5–1477.1) | 1131.2 (834.9–1380.1) | 0.877 (0.565–1.651) | −14.6% |
| WAL bytes/job | 8086 (7991–8106) | 7365 (7314–7378) | 0.911 (0.904–0.922) | **−8.9%** |
| wait-for-slot p99 ms | 4.33 (3.40–6.49) | 4.66 (2.68–7.15) | 1.102 (0.634–1.591) | **+7.6%** |
| handler-to-confirmed p99 ms | 85.42 (56.34–196.12) | 82.93 (69.08–148.44) | 0.860 (0.596–2.163) | −2.9% |

Confirmed: 140,000/140,000 per arm. Duplicates: 0. Both arms ran 7/7 valid rounds.

## Block 2 — tmpfs, 16 slots, fast profile, 7 rounds (`t16fast`)

Start load: **2.56 / 3.95** (13:44:31). 14/14 runs valid, 7 pairs.

```
python3 eng/bench-compare/stage2.py worker --store postgres --tmpfs --slots 16 --rounds 7 \
  --n 20000 --fast-path pg-usage-at-close --claim-ahead 32 --claims-in-flight 2 \
  --out /tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/p3long/t16fast
```

| metric | off median (min–max) | switch median (min–max) | paired ratio median (min–max) | median change |
|---|---|---|---|---|
| jobs/s | 1200.0 (697.7–1892.4) | 1042.4 (819.1–1730.3) | 1.174 (0.480–1.583) | −13.1% |
| WAL bytes/job | 7943 (7772–8060) | 7398 (7319–7433) | 0.928 (0.917–0.956) | **−6.9%** |
| wait-for-slot p99 ms | 4.15 (3.80–158.60) | 5.47 (4.80–10.30) | 1.323 (0.035–1.743) | **+31.8%** |
| handler-to-confirmed p99 ms | 103.03 (84.46–245.09) | 127.90 (83.13–249.16) | 0.988 (0.549–2.460) | **+24.1%** |

Confirmed: 140,000/140,000 per arm. Duplicates: 0. Note the off-arm wait p99 outlier
(158.6 ms in r3) and the 2× spread in both p99s — see the noise note below.

## Block 3 — disk, 16 slots, 3 rounds (`d16`)

Store recreated on disk exactly as `eng/bench-compare/ci/run.py` `reset_store` does:

```
docker rm -f bench-pg
docker run -d --name bench-pg -p 127.0.0.1:55499:5432 -e POSTGRES_PASSWORD=pg postgres:18
docker exec bench-pg pg_isready -U postgres -q      # polled until ready
```

Start load: **3.63 / 4.64** (13:52:25). 6/6 runs valid, 3 pairs.

```
python3 eng/bench-compare/stage2.py worker --store postgres --slots 16 --rounds 3 \
  --n 20000 --fast-path pg-usage-at-close \
  --out /tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/p3long/d16
```

| metric | off median (min–max) | switch median (min–max) | paired ratio median (min–max) | median change |
|---|---|---|---|---|
| jobs/s | 535.3 (481.3–627.2) | 542.4 (425.2–596.1) | 0.950 (0.883–1.013) | +1.3% |
| WAL bytes/job | 7664 (7648–7708) | 7183 (7172–7202) | 0.937 (0.934–0.938) | **−6.3%** |
| wait-for-slot p99 ms | 2.49 (2.13–2.78) | 2.55 (2.03–3.76) | 1.197 (0.730–1.510) | **+2.4%** |
| handler-to-confirmed p99 ms | 73.18 (67.18–84.62) | 87.82 (83.88–107.47) | 1.249 (1.038–1.469) | **+20.0%** |

Confirmed: 60,000/60,000 per arm. Duplicates: 0. Handler p99 is worse on the switch in
**3/3** rounds here (ratios 1.04, 1.47, 1.14) — the most consistent latency signal in the run.

## Block 4 — disk, 64 slots, 3 rounds (`d64`)

Same on-disk container, no `--tmpfs`. Start load: **3.25 / 3.76** (13:57:30). 6/6 runs valid, 3 pairs.

```
python3 eng/bench-compare/stage2.py worker --store postgres --slots 64 --rounds 3 \
  --n 20000 --fast-path pg-usage-at-close \
  --out /tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/p3long/d64
```

| metric | off median (min–max) | switch median (min–max) | paired ratio median (min–max) | median change |
|---|---|---|---|---|
| jobs/s | 1171.9 (697.9–1534.1) | 982.4 (823.1–1411.3) | 1.204 (0.537–1.408) | −16.2% |
| WAL bytes/job | 8056 (7993–8105) | 7329 (7319–7386) | 0.909 (0.904–0.924) | **−9.0%** |
| wait-for-slot p99 ms | 5.51 (3.33–7.61) | 3.93 (3.37–5.94) | 0.781 (0.713–1.012) | −28.7% |
| handler-to-confirmed p99 ms | 70.24 (65.81–258.28) | 89.45 (65.03–94.62) | 0.926 (0.346–1.438) | **+27.3%** |

Confirmed: 60,000/60,000 per arm. Duplicates: 0. The off median handler p99 is inflated by a
258 ms outlier in r3; the other two rounds are 70.2 and 65.8 vs 65.0 and 94.6.

After this block `bench-pg` was put back on tmpfs as instructed:

```
docker rm -f bench-pg
docker run -d --name bench-pg -p 127.0.0.1:55499:5432 -e POSTGRES_PASSWORD=pg \
  --tmpfs /var/lib/postgresql postgres:18
docker exec bench-pg pg_isready -U postgres -q
```

Verified afterwards: `HostConfig.Tmpfs = {"/var/lib/postgresql": ""}`, `pg_isready` accepting.

## Reference — tmpfs, 16 slots, 7 rounds, default profile (run before this task)

Same switch, no claim knobs; directory `.../pab2/p3`. Included for comparison with the new
fast-profile block (start load was not recorded for this pre-existing run).

| metric | off median (min–max) | switch median (min–max) | paired ratio median (min–max) | median change |
|---|---|---|---|---|
| jobs/s | 613.0 (553.3–643.9) | 597.1 (501.8–640.2) | 1.044 (0.784–1.083) | −2.6% |
| WAL bytes/job | 7683 (7668–7694) | 7186 (7166–7218) | 0.935 (0.932–0.938) | **−6.5%** |
| wait-for-slot p99 ms | 3.04 (2.48–4.28) | 3.15 (2.53–6.17) | 0.832 (0.689–2.189) | +3.6% |
| handler-to-confirmed p99 ms | 95.43 (68.94–118.85) | 103.16 (72.14–109.02) | 0.921 (0.740–1.541) | **+8.1%** |

Confirmed: 140,000/140,000 per arm. Duplicates: 0.

---

## Noise caveat (read before the verdict)

The host is shared. Within a single arm, jobs/s varied up to 3× (e.g. t64 off 631 → 1477/s),
and per-run `storeCpuMsPerJob` moved with it (1.44 ms/job on fast runs → 2.89 ms/job on slow
ones at t64), i.e. the swings are host/store CPU contention, not arm behaviour. As a result
the two summary statistics disagree in direction for throughput in three blocks: the
per-arm median says slower, the per-round paired median says faster (t16fast: −13.1% vs
+17.4%; d64: −16.2% vs +20.4%; d16 goes the other way, +1.3% vs −5.0%). Neither is
trustworthy this session; throughput is reported for completeness and is not part of the
gate. WAL bytes/job is the only stable metric (spread within ±2% inside a block).

The p99s are also very noisy — paired handler-p99 ratios span 0.35–2.46 across blocks. The
one consistent latency result is d16, where the switch is worse in 3/3 rounds.

## Verdict against the gate

Gate: **WAL/job down ≥ 2.5%** *and* **p99 no more than 5% worse**, with both p99s reported.

| block | WAL/job | wait-for-slot p99 | handler-to-confirmed p99 | gate |
|---|---|---|---|---|
| 1. tmpfs 64 slots | −8.9% ✅ | +7.6% ❌ | −2.9% ✅ | **fail** (wait p99) |
| 2. tmpfs 16 slots, fast profile | −6.9% ✅ | +31.8% ❌ | +24.1% ❌ | **fail** (both p99s) |
| 3. disk 16 slots | −6.3% ✅ | +2.4% ✅ | +20.0% ❌ | **fail** (handler p99) |
| 4. disk 64 slots | −9.0% ✅ | −28.7% ✅ | +27.3% ❌ | **fail** (handler p99) |
| ref. tmpfs 16 slots, default | −6.5% ✅ | +3.6% ✅ | +8.1% ❌ | **fail** (handler p99) |

**Plain verdict: the WAL target is met with room to spare in every block (6.3–9.0% fewer WAL
bytes per job; paired medians 0.909–0.937), and the switch is functionally clean (all
800,000 jobs confirmed across the four new blocks, zero duplicate handler calls). The latency
target is not met: no block keeps both p99s within +5%.** In the smallest, least noisy block
(disk, 16 slots) the wait-for-slot p99 passes at +2.4% while handler-return-to-confirmed p99
is +20% (worse in 3/3 rounds); at tmpfs 64 slots handler p99 is fine (−2.9%) but wait p99 is
+7.6%; the fast-profile and disk-64 blocks show large handler-p99 medians that are partly
outlier-driven. Given the size and spread of the p99 noise, the honest reading is: **WAL
regression gate passes; the latency gate is not demonstrated — the switch looks mildly worse
on handler-to-confirmed latency (roughly +8% to +20% by medians in the steadier blocks) and
the current P3 body of evidence does not clear the 5% p99 criterion in any configuration
tested.**
