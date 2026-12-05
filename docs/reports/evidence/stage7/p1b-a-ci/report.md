# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 4357
  bar [3961.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 3,941–4,260 | 3,961 | 252 | – | – | 0.40 | 1,197 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 16279
  bar [14799.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 14,045–15,539 | 14,799 | 67.6 | – | – | 0.19 | 1,213 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 852
  bar [774.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 768–785 | 774 | 1.1 | 2.4 | 1.7 | 2,456 | 4,080 | – | 75.7 | 49.7 | 2.0 | 2,665 | 47,903 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2432
  bar [2210.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,189–2,239 | 2,211 | 6.5 | 15.9 | 1.6 | 2,447 | 4,185 | – | 134 | 186 | 1.6 | 2,490 | 22,672 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2155
  bar [1959.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,957–2,008 | 1,959 | 25.9 | 119 | 1.9 | 2,481 | 4,658 | – | 127 | 214 | 1.9 | 2,526 | 14,696 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 7825
  bar [7113.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,921–7,156 | 7,113 | 0.19 | 1,643 | 3,401 | – | 85.7 | 41.5 | 0.23 | 1,664 | 9,480 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 7367
  bar [6697]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,515–6,799 | 6,697 | 0.19 | 1,650 | 3,410 | – | 78.2 | 44.6 | 0.22 | 1,671 | 9,330 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2350
  bar [2136.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,120–2,156 | 2,137 | 2,136 | 2,137 | 100 | 1.1 | 3,687 | 7,653 | – | 104 | 128 | 694 | 1.3 | 5,361 | 40,193 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 3545
  bar [3222.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 3,207–3,288 | 3,223 | 3,224 | 3,223 | 100 | 0.83 | 3,577 | 7,995 | – | 116 | 149 | 730 | 1.1 | 5,249 | 29,182 |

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
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.8 | 53.6 | 80.0 | 100 | 27.2 | 98.3 | 25.7 | 606 | 5.4 | 7,370 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 549
  bar [499.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 500 | 38.1 | 203 | 100 | 61.6 | 112 | 101 | 779 | 3.4 | 6,683 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 774 → – | 2,211 → – | 1,959 → – | 7,113 → – | 6,697 → – | 2,137 → – | 3,223 → – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 7,113 | 7,030 | 1.012 | 1.018, 1.037, 1.026, 0.984, 1.002 | 0.984–1.037 |
| Runwick PostgreSQL | normal bulk-100 | 6,697 | 6,781 | 0.988 | 0.991, 0.961, 0.988, 0.991, 0.985 | 0.961–0.991 |
| Runwick PostgreSQL | normal drain-w16 | 2,137 | 2,012 | 1.062 | 1.041, 1.055, 1.062, 1.079, 1.068 | 1.041–1.079 |
| Runwick PostgreSQL | normal drain-w64 | 3,223 | 3,152 | 1.022 | 1.017, 1.045, 1.036, 1.034, 1.017 | 1.017–1.045 |
| Runwick PostgreSQL | normal enqueue-c1 | 774 | 778 | 0.995 | 0.995, 1.008, 0.986, 0.991, 0.997 | 0.986–1.008 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,211 | 2,206 | 1.002 | 1.028, 1.005, 1.001, 1.015, 0.992 | 0.992–1.028 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,959 | 1,962 | 0.998 | 1.041, 1.024, 0.988, 0.982, 1.005 | 0.982–1.041 |
| Runwick PostgreSQL | normal steady-100 | 99.8 | 99.9 | 0.999 | 1.001, 0.999, 1.000, 0.999, 0.999 | 0.999–1.001 |
| Runwick PostgreSQL | normal steady-500 | 500 | 499 | 1.000 | 1.000, 1.001, 1.000, 1.000, 1.000 | 1.000–1.001 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-211-gdb5fa979 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-211-gdb5fa979 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | db5fa979 |
| runwick-pg@base--normal | runwick v0.1.5-210-g3d145164 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 3d145164 |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | db5fa979 |
