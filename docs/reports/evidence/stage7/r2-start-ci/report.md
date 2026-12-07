# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 2288
  bar [2079.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 1,898–2,089 | 2,080 | 481 | – | – | 0.62 | – | 0.99 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 19111
  bar [17373.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 15,195–17,716 | 17,374 | 57.6 | – | – | 0.11 | – | 0.98 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 1973
  bar [890.6, 1555.5, 1793.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 807–906 | 891 | 1.0 | 2.8 | 1.4 | 2,900 | – | 21.0 | 96.6 | 27.4 | 1.8 | 2,970 | 7,913 |
| Wolverine (.NET, Redis) | 5 | 1,531–1,577 | 1,556 | 0.58 | 1.2 | 0.72 | 1,957 | – | 0.99 | 52.5 | 6.4 | 1.3 | 1,978 | 5,865 |
| BullMQ (Node, Redis) | 5 | 1,652–1,812 | 1,794 | 0.52 | 1.1 | 0.35 | 1,553 | – | 9.0 | 46.8 | 26.9 | 0.48 | 1,579 | 5,720 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 11077
  bar [3103, 10069.7, 8421.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,366–3,161 | 3,103 | 4.8 | 8.7 | 0.77 | 2,552 | – | 21.0 | 145 | 70.4 | 0.85 | 2,556 | 4,239 |
| Wolverine (.NET, Redis) | 5 | 9,832–10,141 | 10,070 | 1.4 | 4.6 | 0.25 | 1,817 | – | 0.99 | 64.7 | 7.9 | 0.37 | 1,827 | 2,578 |
| BullMQ (Node, Redis) | 5 | 7,967–8,710 | 8,422 | 1.7 | 4.6 | 0.18 | 1,504 | – | 9.0 | 86.5 | 60.3 | 0.20 | 1,509 | 2,171 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 17851
  bar [3129.2, 16228.6, 11516.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,801–3,258 | 3,129 | 19.1 | 31.2 | 0.79 | 2,532 | – | 21.0 | 145 | 76.0 | 0.88 | 2,536 | 5,115 |
| Wolverine (.NET, Redis) | 5 | 15,267–16,480 | 16,229 | 3.4 | 11.4 | 0.17 | 1,775 | – | 0.99 | 52.5 | 6.1 | 0.29 | 1,803 | 2,139 |
| BullMQ (Node, Redis) | 5 | 10,496–11,875 | 11,517 | 5.2 | 10.8 | 0.16 | 1,493 | – | 9.0 | 107 | 67.1 | 0.19 | 1,496 | 1,803 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 15391
  bar [6359.3, 13991.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 6,210–6,457 | 6,359 | 0.23 | 1,889 | – | 3.2 | 87.6 | 49.4 | 0.27 | 1,891 | 3,472 |
| BullMQ (Node, Redis) | 5 | 13,677–14,036 | 13,992 | 0.09 | 1,430 | – | 9.0 | 66.2 | 53.7 | 0.10 | 1,430 | 1,718 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 14628
  bar [6477.6, 13297.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 6,248–6,581 | 6,478 | 0.23 | 1,889 | – | 3.2 | 87.6 | 50.9 | 0.27 | 1,891 | 3,477 |
| BullMQ (Node, Redis) | 5 | 12,930–13,821 | 13,298 | 0.08 | 1,431 | – | 9.0 | 60.2 | 58.0 | 0.10 | 1,432 | 1,944 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 6257
  bar [2027.8, 4855.5, 5688.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 1,988–2,066 | 2,028 | 2,028 | 2,028 | 100 | 0.92 | 3,920 | – | 13.8 | 103 | 66.8 | 167 | 1.2 | 6,013 | 9,461 |
| Wolverine (.NET, Redis) | 5 | 4,165–4,930 | 4,856 | 7,297 | 4,856 | 100 | 0.48 | 1,879 | – | 1.1 | 112 | 12.2 | 92.9 | 0.82 | 3,704 | 3,990 |
| BullMQ (Node, Redis) | 5 | 5,426–5,703 | 5,688 | – | 5,688 | 100 | 0.26 | 2,061 | – | 27.9 | 67.4 | 72.9 | 98.4 | 0.36 | 3,498 | 3,622 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 7874
  bar [3096.0, 6207.3, 7158.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,059–3,138 | 3,096 | 3,096 | 3,096 | 100 | 0.67 | 3,666 | – | 9.1 | 106 | 68.7 | 168 | 0.97 | 5,759 | 7,759 |
| Wolverine (.NET, Redis) | 5 | 6,001–6,225 | 6,207 | 12,005 | 6,207 | 100 | 0.38 | 1,856 | – | 1.1 | 102 | 10.3 | 89.6 | 0.72 | 3,681 | 3,175 |
| BullMQ (Node, Redis) | 5 | 6,904–7,394 | 7,158 | – | 7,158 | 100 | 0.25 | 2,046 | – | 27.9 | 77.5 | 78.0 | 99.0 | 0.35 | 3,481 | 3,212 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 110
  bar [100, 97.2, 100]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 99.9–100 | 100 | 27.6 | 52.3 | 100 | 31.7 | 118 | 10.4 | 152 | 4.4 | 7,803 | dispatch → stored finish |
| Wolverine (.NET, Redis) | 5 | 97.2–97.2 | 97.2 | 306 | 963 | 100 | 22.1 | 248 | 2.5 | 89.5 | 2.9 | 3,996 | send → handler return |
| BullMQ (Node, Redis) | 5 | 100–100 | 100 | 2.0 | 5.0 | 100 | 10.8 | 132 | 8.6 | 54.9 | 2.0 | 6,019 | add → completed event |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 550
  bar [499.8, 484, 499.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 500–500 | 500 | 15.3 | 53.5 | 100 | 85.3 | 124 | 43.1 | 163 | 2.6 | 7,391 | dispatch → stored finish |
| Wolverine (.NET, Redis) | 5 | 484–484 | 484 | 449 | 988 | 100 | 45.0 | 265 | 7.0 | 70.5 | 1.3 | 3,887 | send → handler return |
| BullMQ (Node, Redis) | 5 | 500–500 | 500 | 3.0 | 7.0 | 100 | 34.1 | 140 | 35.1 | 74.0 | 1.4 | 5,492 | add → completed event |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | 891 → 1,614 (BullMQ) | 3,103 → 9,063 (Wolverine) | 3,129 → 14,606 (Wolverine) | 6,359 → 12,593 (BullMQ) | 6,478 → 11,968 (BullMQ) | 2,028 → 5,119 (BullMQ) | 3,096 → 6,442 (BullMQ) |
| SQLite | – | – | – | – | – | – | – |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| Redis | 620 | 481 | 139 |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick Redis | normal bulk | 6,359 | 5,847 | 1.088 | 1.055, 1.145, 1.062, 1.099, 1.066 | 1.055–1.145 |
| Runwick Redis | normal bulk-100 | 6,478 | 5,765 | 1.124 | 1.138, 1.124, 1.091, 1.137, 1.100 | 1.091–1.138 |
| Runwick Redis | normal drain-w16 | 2,028 | 2,005 | 1.012 | 1.003, 1.012, 0.992, 1.012, 1.008 | 0.992–1.012 |
| Runwick Redis | normal drain-w64 | 3,096 | 3,100 | 0.999 | 0.978, 1.009, 0.987, 1.012, 1.012 | 0.978–1.012 |
| Runwick Redis | normal enqueue-c1 | 891 | 838 | 1.063 | 0.945, 1.073, 1.063, 1.108, 1.062 | 0.945–1.108 |
| Runwick Redis | normal enqueue-c16 | 3,103 | 2,966 | 1.046 | 0.808, 1.025, 1.051, 1.059, 1.066 | 0.808–1.066 |
| Runwick Redis | normal enqueue-c64 | 3,129 | 2,988 | 1.047 | 0.937, 1.039, 1.033, 1.076, 1.093 | 0.937–1.093 |
| Runwick Redis | normal steady-100 | 100 | 100 | 1.000 | 1.001, 1.000, 0.999, 0.999, 1.001 | 0.999–1.001 |
| Runwick Redis | normal steady-500 | 500 | 500 | 1.000 | 1.000, 1.000, 1.000, 1.001, 1.000 | 1.000–1.001 |

**Not applicable:** wolverine-redis bulk, wolverine-redis bulk-100 (no bulk-enqueue API).

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, runwick-redis@base, wolverine-redis, bullmq | v0.1.5-256-g999771fa | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| bullmq--normal | bullmq 6.7.2 | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | 999771fa |
| runwick-redis--normal | runwick v0.1.5-256-g999771fa | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | 999771fa |
| runwick-redis@base--normal | runwick v0.1.5-168-gc86a5145 | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | c86a5145 |
| wolverine-redis--normal | wolverine 6.65.1 (redis) | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | 999771fa |
| writefloor-redis--normal | writefloor-redis | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | 999771fa |
