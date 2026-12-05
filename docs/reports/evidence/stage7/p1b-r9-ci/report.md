# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 2635
  bar [2395.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 2,179–2,512 | 2,396 | 417 | – | – | 0.49 | 1,203 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 13996
  bar [12723.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 11,794–13,164 | 12,724 | 78.6 | – | – | 0.21 | 1,213 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 743
  bar [675.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 650–710 | 676 | 1.3 | 2.5 | 1.8 | 2,411 | 3,967 | – | 75.0 | 44.1 | 2.1 | 2,614 | 23,808 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2377
  bar [2161.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,034–2,198 | 2,161 | 6.5 | 17.3 | 1.6 | 2,402 | 4,081 | – | 130 | 178 | 1.6 | 2,443 | 10,931 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 1966
  bar [1787.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,769–1,849 | 1,788 | 28.7 | 117 | 2.1 | 2,436 | 4,560 | – | 116 | 223 | 2.1 | 2,479 | 7,056 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 7711
  bar [7009.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,627–7,114 | 7,010 | 0.19 | 1,640 | 3,289 | – | 89.8 | 34.9 | 0.23 | 1,661 | 4,633 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 7481
  bar [6800.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,580–7,074 | 6,800 | 0.19 | 1,652 | 3,299 | – | 83.4 | 40.1 | 0.22 | 1,673 | 3,712 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 1887
  bar [1715.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,646–1,865 | 1,715 | 1,716 | 1,715 | 100 | 1.1 | 3,729 | 7,514 | – | 91.9 | 112 | 705 | 1.4 | 5,402 | 21,646 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 3323
  bar [3020.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,823–3,127 | 3,021 | 3,022 | 3,021 | 100 | 0.86 | 3,594 | 7,836 | – | 116 | 138 | 717 | 1.1 | 5,266 | 12,719 |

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
| Runwick PostgreSQL | 5 | 99.7–99.9 | 99.8 | 55.0 | 82.6 | 100 | 30.3 | 100 | 30.0 | 590 | 6.2 | 7,559 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 550
  bar [499.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 495–500 | 500 | 28.0 | 272 | 100 | 77.6 | 115 | 133 | 760 | 4.4 | 7,089 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 676 → – | 2,161 → – | 1,788 → – | 7,010 → – | 6,800 → – | 1,715 → – | 3,021 → – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 7,010 | 6,659 | 1.053 | 0.941, 0.995, 1.053, 1.024, 1.072 | 0.941–1.072 |
| Runwick PostgreSQL | normal bulk-100 | 6,800 | 6,344 | 1.072 | 1.101, 1.025, 1.095, 1.037, 1.018 | 1.018–1.101 |
| Runwick PostgreSQL | normal drain-w16 | 1,715 | 1,680 | 1.021 | 1.019, 1.037, 1.029, 1.027, 1.074 | 1.019–1.074 |
| Runwick PostgreSQL | normal drain-w64 | 3,021 | 2,842 | 1.063 | 1.103, 1.047, 1.049, 1.029, 1.041 | 1.029–1.103 |
| Runwick PostgreSQL | normal enqueue-c1 | 676 | 443 | 1.525 | 1.469, 1.542, 1.552, 1.550, 1.457 | 1.457–1.552 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,161 | 1,320 | 1.637 | 1.575, 1.730, 1.628, 1.541, 1.564 | 1.541–1.730 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,788 | 1,078 | 1.658 | 1.658, 1.645, 1.728, 1.640, 1.523 | 1.523–1.728 |
| Runwick PostgreSQL | normal steady-100 | 99.8 | 99.8 | 1.000 | 1.001, 1.000, 1.000, 0.999, 1.000 | 0.999–1.001 |
| Runwick PostgreSQL | normal steady-500 | 500 | 500 | 1.000 | 1.001, 0.991, 1.000, 1.000, 1.000 | 0.991–1.001 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-192-gbbecdb5c | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-192-gbbecdb5c | Intel(R) Xeon(R) 6973P-C | 4 | 15,982 | bbecdb5c |
| runwick-pg@base--normal | runwick v0.1.5-191-g1da06fba | Intel(R) Xeon(R) 6973P-C | 4 | 15,982 | 1da06fba |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6973P-C | 4 | 15,982 | bbecdb5c |
