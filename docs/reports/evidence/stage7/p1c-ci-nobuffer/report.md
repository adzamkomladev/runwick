# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 4496
  bar [4087]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 3,969–4,268 | 4,087 | 245 | – | – | 0.41 | 1,198 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 16297
  bar [14815.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 14,261–15,612 | 14,815 | 67.5 | – | – | 0.19 | 1,212 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 849
  bar [768.9, 771.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 746–781 | 769 | 1.1 | 2.4 | 1.7 | 2,456 | 4,080 | – | 74.7 | 50.1 | 2.0 | 2,664 | 47,911 |
| Runwick PostgreSQL (fast worker) | 5 | 758–781 | 772 | 1.2 | 2.5 | 1.7 | 2,456 | 4,080 | – | 75.6 | 50.1 | 2.0 | 2,664 | 47,895 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 2389
  bar [2172.1, 2150.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,102–2,210 | 2,172 | 6.6 | 16.5 | 1.6 | 2,448 | 4,189 | – | 130 | 188 | 1.7 | 2,491 | 22,679 |
| Runwick PostgreSQL (fast worker) | 5 | 2,131–2,176 | 2,151 | 6.7 | 16.3 | 1.6 | 2,448 | 4,187 | – | 134 | 186 | 1.7 | 2,490 | 22,600 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 2022
  bar [1814.9, 1838.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,760–1,865 | 1,815 | 28.4 | 120 | 2.0 | 2,485 | 4,682 | – | 113 | 229 | 2.1 | 2,529 | 14,751 |
| Runwick PostgreSQL (fast worker) | 5 | 1,783–1,886 | 1,838 | 27.7 | 115 | 2.0 | 2,485 | 4,676 | – | 114 | 228 | 2.1 | 2,528 | 14,767 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 7741
  bar [7037.7, 6985.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,963–7,118 | 7,038 | 0.20 | 1,642 | 3,401 | – | 88.0 | 41.2 | 0.23 | 1,663 | 9,499 |
| Runwick PostgreSQL (fast worker) | 5 | 6,727–7,255 | 6,986 | 0.19 | 1,643 | 3,401 | – | 87.3 | 41.7 | 0.23 | 1,664 | 9,493 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 7150
  bar [6366.2, 6500]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,289–6,795 | 6,366 | 0.20 | 1,650 | 3,410 | – | 75.0 | 45.0 | 0.23 | 1,670 | 9,330 |
| Runwick PostgreSQL (fast worker) | 5 | 6,342–6,702 | 6,500 | 0.20 | 1,649 | 3,413 | – | 76.9 | 44.8 | 0.23 | 1,670 | 9,332 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 2550
  bar [1393.0, 2318.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,381–1,441 | 1,393 | 1,393 | 1,393 | 100 | 1.8 | 4,129 | 7,332 | – | 98.2 | 160 | 715 | 2.1 | 5,803 | 45,480 |
| Runwick PostgreSQL (fast worker) | 5 | 2,294–2,341 | 2,319 | 2,319 | 2,319 | 100 | 1.4 | 3,817 | 7,474 | – | 122 | 183 | 723 | 1.7 | 5,490 | 41,119 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 3385
  bar [2552.0, 3077.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,485–2,599 | 2,552 | 2,552 | 2,552 | 100 | 1.1 | 3,698 | 7,696 | – | 115 | 158 | 728 | 1.4 | 5,369 | 28,625 |
| Runwick PostgreSQL (fast worker) | 5 | 3,051–3,129 | 3,077 | 3,077 | 3,077 | 100 | 1.1 | 3,662 | 7,877 | – | 127 | 182 | 744 | 1.4 | 5,333 | 28,392 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 110
  bar [100, 99.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.9–100 | 100 | 28.8 | 57.5 | 100 | 28.6 | 125 | 37.9 | 589 | 6.9 | 8,064 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 99.9–100 | 99.9 | 36.0 | 102 | 100 | 27.9 | 126 | 35.8 | 591 | 6.6 | 8,062 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 550
  bar [499.7, 499.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 500 | 9.1 | 318 | 100 | 80.4 | 133 | 174 | 789 | 5.2 | 7,646 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 499–500 | 499 | 38.5 | 209 | 100 | 55.2 | 134 | 114 | 775 | 3.5 | 6,637 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 769 → – | 2,172 → – | 1,815 → – | 7,038 → – | 6,366 → – | 1,393 → – | 2,552 → – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--no-buffered-finish --combined-finish-claim`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 7,038 | 6,947 | 1.013 | 0.994, 1.013, 1.039, 1.023, 0.983 | 0.983–1.039 |
| Runwick PostgreSQL (fast worker) | normal bulk | 6,986 | 6,820 | 1.024 | 0.986, 1.044, 1.006, 0.985, 1.088 | 0.985–1.088 |
| Runwick PostgreSQL | normal bulk-100 | 6,366 | 6,492 | 0.981 | 0.979, 1.067, 0.997, 0.975, 0.974 | 0.974–1.067 |
| Runwick PostgreSQL (fast worker) | normal bulk-100 | 6,500 | 6,535 | 0.995 | 1.025, 0.979, 0.981, 0.960, 1.037 | 0.960–1.037 |
| Runwick PostgreSQL | normal drain-w16 | 1,393 | 1,895 | 0.735 | 0.736, 0.766, 0.743, 0.723, 0.735 | 0.723–0.766 |
| Runwick PostgreSQL (fast worker) | normal drain-w16 | 2,319 | 3,142 | 0.738 | 0.736, 0.738, 0.738, 0.755, 0.741 | 0.736–0.755 |
| Runwick PostgreSQL | normal drain-w64 | 2,552 | 3,084 | 0.827 | 0.813, 0.843, 0.825, 0.826, 0.825 | 0.813–0.843 |
| Runwick PostgreSQL (fast worker) | normal drain-w64 | 3,077 | 3,704 | 0.831 | 0.835, 0.831, 0.828, 0.845, 0.821 | 0.821–0.845 |
| Runwick PostgreSQL | normal enqueue-c1 | 769 | 773 | 0.995 | 0.961, 0.995, 1.017, 1.010, 0.988 | 0.961–1.017 |
| Runwick PostgreSQL (fast worker) | normal enqueue-c1 | 772 | 768 | 1.005 | 1.012, 0.990, 1.006, 1.005, 1.010 | 0.990–1.012 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,172 | 2,153 | 1.009 | 1.017, 1.009, 1.017, 1.005, 0.992 | 0.992–1.017 |
| Runwick PostgreSQL (fast worker) | normal enqueue-c16 | 2,151 | 2,195 | 0.980 | 0.975, 0.971, 0.990, 0.979, 1.005 | 0.971–1.005 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,815 | 1,789 | 1.015 | 0.968, 1.016, 1.005, 1.016, 1.016 | 0.968–1.016 |
| Runwick PostgreSQL (fast worker) | normal enqueue-c64 | 1,838 | 1,823 | 1.009 | 0.979, 0.985, 1.058, 1.014, 0.983 | 0.979–1.058 |
| Runwick PostgreSQL | normal steady-100 | 100 | 99.9 | 1.001 | 1.000, 1.001, 1.001, 1.002, 1.001 | 1.000–1.002 |
| Runwick PostgreSQL (fast worker) | normal steady-100 | 99.9 | 99.8 | 1.001 | 1.002, 1.000, 1.001, 1.003, 1.001 | 1.000–1.003 |
| Runwick PostgreSQL | normal steady-500 | 500 | 500 | 1.000 | 1.001, 1.000, 1.000, 1.001, 1.000 | 1.000–1.001 |
| Runwick PostgreSQL (fast worker) | normal steady-500 | 499 | 499 | 1.000 | 1.000, 1.000, 1.001, 1.001, 1.001 | 1.000–1.001 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base, runwick-pg-fast, runwick-pg-fast@base | v0.1.5-230-g14e5f810 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-230-g14e5f810 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 14e5f810 |
| runwick-pg-fast--normal | runwick v0.1.5-230-g14e5f810 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 14e5f810 |
| runwick-pg-fast@base--normal | runwick v0.1.5-230-g14e5f810 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 14e5f810 |
| runwick-pg@base--normal | runwick v0.1.5-230-g14e5f810 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 14e5f810 |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 14e5f810 |
