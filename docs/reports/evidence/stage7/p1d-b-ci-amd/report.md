# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 2294
  bar [2085.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 1,536–2,479 | 2,085 | 480 | – | – | 0.64 | 1,196 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 9356
  bar [8505]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 7,146–9,407 | 8,505 | 118 | – | – | 0.29 | 1,212 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 752
  bar [683.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 657–699 | 684 | 1.0 | 8.4 | 1.7 | 2,456 | 4,080 | – | 74.1 | 44.0 | 2.1 | 2,663 | 23,951 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2164
  bar [1967]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,793–1,996 | 1,967 | 6.5 | 30.5 | 1.6 | 2,449 | 4,200 | – | 96.3 | 185 | 1.7 | 2,491 | 10,927 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 1833
  bar [1666.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,578–1,694 | 1,667 | 29.4 | 159 | 2.0 | 2,488 | 4,679 | – | 84.6 | 222 | 2.1 | 2,532 | 7,005 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 7190
  bar [6536.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 5,660–6,656 | 6,537 | 0.19 | 1,640 | 3,402 | – | 72.8 | 43.6 | 0.23 | 1,661 | 4,750 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 6861
  bar [6237.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 5,598–6,696 | 6,238 | 0.20 | 1,651 | 3,415 | – | 73.7 | 47.1 | 0.24 | 1,671 | 4,669 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 1669
  bar [1517.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,447–1,551 | 1,517 | 1,518 | 1,517 | 100 | 1.2 | 3,734 | 7,588 | – | 76.5 | 108 | 695 | 1.5 | 5,407 | 20,348 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2784
  bar [2530.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,476–2,683 | 2,531 | 2,531 | 2,531 | 100 | 0.97 | 3,596 | 7,885 | – | 104 | 140 | 730 | 1.3 | 5,269 | 13,809 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 110
  bar [99.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.8 | 58.6 | 245 | 100 | 31.4 | 110 | 32.7 | 662 | 6.6 | 7,695 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 547
  bar [497.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 488–500 | 497 | 42.8 | 369 | 100 | 67.0 | 123 | 112 | 793 | 3.8 | 6,695 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 684 → – | 1,967 → – | 1,667 → – | 6,537 → – | 6,238 → – | 1,517 → – | 2,531 → – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 6,537 | 5,912 | 1.106 | 1.067, 1.127, 1.126, 1.043, 1.048 | 1.043–1.127 |
| Runwick PostgreSQL | normal bulk-100 | 6,238 | 5,483 | 1.138 | 1.139, 1.112, 1.259, 1.138, 1.071 | 1.071–1.259 |
| Runwick PostgreSQL | normal drain-w16 | 1,517 | 1,432 | 1.060 | 0.992, 1.081, 1.011, 1.115, 0.937 | 0.937–1.115 |
| Runwick PostgreSQL | normal drain-w64 | 2,531 | 2,459 | 1.029 | 1.002, 1.091, 1.060, 1.031, 0.970 | 0.970–1.091 |
| Runwick PostgreSQL | normal enqueue-c1 | 684 | 617 | 1.108 | 1.017, 1.330, 1.665, 0.965, 1.134 | 0.965–1.665 |
| Runwick PostgreSQL | normal enqueue-c16 | 1,967 | 1,819 | 1.082 | 0.967, 1.144, 1.186, 1.037, 1.088 | 0.967–1.186 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,667 | 1,487 | 1.120 | 1.053, 1.138, 1.061, 0.983, 1.374 | 0.983–1.374 |
| Runwick PostgreSQL | normal steady-100 | 99.8 | 99.8 | 1.000 | 1.000, 0.999, 1.000, 1.001, 1.002 | 0.999–1.002 |
| Runwick PostgreSQL | normal steady-500 | 497 | 493 | 1.009 | 1.019, 1.013, 0.997, 0.997, 1.005 | 0.997–1.019 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-233-gf6826f6d | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-233-gf6826f6d | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | f6826f6d |
| runwick-pg@base--normal | runwick v0.1.5-232-gba59b4dd | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | ba59b4dd |
| writefloor-pg--normal | writefloor-postgres | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | f6826f6d |
