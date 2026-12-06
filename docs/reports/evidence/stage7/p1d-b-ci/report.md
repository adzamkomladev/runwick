# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 4734
  bar [4303.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 4,127–4,412 | 4,303 | 232 | – | – | 0.39 | 1,198 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 16232
  bar [14756.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 14,261–16,152 | 14,756 | 67.8 | – | – | 0.19 | 1,213 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 949
  bar [862.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 840–874 | 863 | 1.0 | 2.4 | 1.6 | 2,455 | 4,080 | – | 79.9 | 53.8 | 2.0 | 2,662 | 47,886 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2636
  bar [2396.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,349–2,433 | 2,396 | 5.9 | 15.8 | 1.4 | 2,447 | 4,193 | – | 113 | 205 | 1.5 | 2,489 | 22,420 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2111
  bar [1919.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,891–1,967 | 1,919 | 26.0 | 112 | 1.9 | 2,483 | 4,710 | – | 98.6 | 238 | 2.0 | 2,527 | 14,503 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 8114
  bar [7376.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 7,307–7,883 | 7,377 | 0.18 | 1,643 | 3,403 | – | 80.6 | 42.9 | 0.21 | 1,663 | 9,508 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 8388
  bar [7625.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 7,488–7,870 | 7,625 | 0.18 | 1,650 | 3,413 | – | 77.3 | 51.4 | 0.21 | 1,671 | 9,334 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 2076
  bar [1887.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,873–1,928 | 1,887 | 1,887 | 1,887 | 100 | 1.1 | 3,726 | 7,555 | – | 92.3 | 126 | 694 | 1.4 | 5,399 | 40,267 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg"]
  y-axis "jobs/s" 0 --> 3367
  bar [3060.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,996–3,127 | 3,061 | 3,061 | 3,061 | 100 | 0.86 | 3,595 | 7,875 | – | 110 | 150 | 729 | 1.1 | 5,268 | 27,458 |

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
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.8 | 53.8 | 80.6 | 100 | 29.2 | 98.8 | 29.3 | 591 | 6.0 | 7,589 | dispatch → stored finish |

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
| Runwick PostgreSQL | 5 | 499–500 | 500 | 29.3 | 229 | 100 | 68.5 | 125 | 129 | 769 | 4.1 | 7,104 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 863 → – | 2,396 → – | 1,919 → – | 7,377 → – | 7,625 → – | 1,887 → – | 3,061 → – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 7,377 | 6,941 | 1.063 | 1.164, 1.136, 1.062, 1.044, 1.038 | 1.038–1.164 |
| Runwick PostgreSQL | normal bulk-100 | 7,625 | 6,358 | 1.199 | 1.160, 1.205, 1.199, 1.190, 1.227 | 1.160–1.227 |
| Runwick PostgreSQL | normal drain-w16 | 1,887 | 1,903 | 0.992 | 0.988, 1.002, 1.010, 0.998, 1.008 | 0.988–1.010 |
| Runwick PostgreSQL | normal drain-w64 | 3,061 | 3,027 | 1.011 | 1.004, 1.033, 1.011, 0.979, 1.013 | 0.979–1.033 |
| Runwick PostgreSQL | normal enqueue-c1 | 863 | 774 | 1.115 | 1.117, 1.089, 1.134, 1.086, 1.121 | 1.086–1.134 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,396 | 2,167 | 1.106 | 1.116, 1.102, 1.087, 1.106, 1.126 | 1.087–1.126 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,919 | 1,802 | 1.065 | 1.049, 1.077, 1.065, 1.101, 1.062 | 1.049–1.101 |
| Runwick PostgreSQL | normal steady-100 | 99.8 | 99.8 | 1.000 | 1.000, 1.001, 1.000, 1.000, 1.001 | 1.000–1.001 |
| Runwick PostgreSQL | normal steady-500 | 500 | 499 | 1.001 | 1.000, 1.000, 1.001, 1.001, 0.999 | 0.999–1.001 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-233-gf6826f6d | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-233-gf6826f6d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | f6826f6d |
| runwick-pg@base--normal | runwick v0.1.5-232-gba59b4dd | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | ba59b4dd |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | f6826f6d |
