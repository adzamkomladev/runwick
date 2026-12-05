# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 4629
  bar [4208.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 4,001–4,318 | 4,208 | 238 | – | – | 0.40 | 1,200 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 16234
  bar [14758.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 13,677–15,081 | 14,758 | 67.8 | – | – | 0.19 | 1,213 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 873
  bar [793.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 779–806 | 793 | 1.1 | 2.1 | 1.7 | 2,456 | 3,807 | – | 76.6 | 50.6 | 2.0 | 2,664 | 47,337 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2458
  bar [2234.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,220–2,248 | 2,235 | 6.5 | 15.8 | 1.6 | 2,448 | 3,912 | – | 134 | 185 | 1.6 | 2,490 | 22,061 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2298
  bar [2089.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,004–2,107 | 2,089 | 25.0 | 111 | 1.7 | 2,479 | 4,368 | – | 127 | 212 | 1.8 | 2,523 | 14,008 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 8428
  bar [7662]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 7,396–8,062 | 7,662 | 0.17 | 1,643 | 3,127 | – | 84.7 | 41.6 | 0.21 | 1,664 | 8,934 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 7915
  bar [7195.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 7,007–7,406 | 7,195 | 0.17 | 1,650 | 3,136 | – | 76.9 | 44.0 | 0.20 | 1,671 | 7,107 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2273
  bar [2066.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,062–2,131 | 2,067 | 2,067 | 2,067 | 100 | 1.1 | 3,724 | 7,324 | – | 104 | 123 | 688 | 1.3 | 5,397 | 40,511 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 3543
  bar [3221.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 3,189–3,274 | 3,221 | 3,222 | 3,221 | 100 | 0.81 | 3,595 | 7,675 | – | 118 | 142 | 706 | 1.1 | 5,267 | 24,532 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 110
  bar [99.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.9 | 53.7 | 79.4 | 100 | 27.9 | 95.9 | 23.2 | 567 | 5.3 | 7,536 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 549
  bar [499.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 499 | 35.9 | 199 | 100 | 66.0 | 114 | 99.3 | 749 | 3.4 | 6,844 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 793 → – | 2,235 → – | 2,089 → – | 7,662 → – | 7,195 → – | 2,067 → – | 3,221 → – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 7,662 | 7,507 | 1.021 | 1.060, 1.074, 1.010, 1.066, 0.981 | 0.981–1.074 |
| Runwick PostgreSQL | normal bulk-100 | 7,195 | 6,915 | 1.041 | 1.041, 1.048, 1.063, 1.011, 1.054 | 1.011–1.063 |
| Runwick PostgreSQL | normal drain-w16 | 2,067 | 2,063 | 1.002 | 1.001, 1.006, 1.033, 0.993, 1.022 | 0.993–1.033 |
| Runwick PostgreSQL | normal drain-w64 | 3,221 | 3,230 | 0.997 | 1.006, 0.990, 1.011, 0.992, 1.034 | 0.990–1.034 |
| Runwick PostgreSQL | normal enqueue-c1 | 793 | 792 | 1.002 | 1.003, 0.993, 1.013, 0.993, 1.011 | 0.993–1.013 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,235 | 2,234 | 1.001 | 0.990, 1.000, 1.005, 1.003, 1.006 | 0.990–1.006 |
| Runwick PostgreSQL | normal enqueue-c64 | 2,089 | 2,060 | 1.014 | 0.976, 1.004, 1.007, 1.004, 1.019 | 0.976–1.019 |
| Runwick PostgreSQL | normal steady-100 | 99.9 | 99.8 | 1.001 | 1.000, 1.001, 1.000, 1.000, 1.001 | 1.000–1.001 |
| Runwick PostgreSQL | normal steady-500 | 499 | 499 | 1.000 | 0.999, 1.000, 1.000, 1.000, 1.001 | 0.999–1.001 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-217-g21fa9cfc | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-217-g21fa9cfc | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 21fa9cfc |
| runwick-pg@base--normal | runwick v0.1.5-216-g2d6b16d4 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 2d6b16d4 |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 21fa9cfc |
