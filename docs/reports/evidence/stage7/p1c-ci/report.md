# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 2216
  bar [2014.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 1,994–2,028 | 2,015 | 496 | – | – | 0.67 | 1,202 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 10805
  bar [9822.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 9,586–10,399 | 9,822 | 102 | – | – | 0.28 | 1,212 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 608
  bar [544.3, 552.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 530–554 | 544 | 1.6 | 3.3 | 2.4 | 2,457 | 4,080 | – | 76.3 | 49.8 | 2.8 | 2,666 | 23,951 |
| Runwick PostgreSQL (fast worker) | 5 | 546–557 | 553 | 1.6 | 3.1 | 2.4 | 2,457 | 4,085 | – | 78.4 | 49.8 | 2.8 | 2,666 | 23,955 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 1801
  bar [1605, 1637.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,593–1,636 | 1,605 | 8.7 | 23.4 | 2.2 | 2,453 | 4,194 | – | 124 | 195 | 2.2 | 2,495 | 11,129 |
| Runwick PostgreSQL (fast worker) | 5 | 1,581–1,664 | 1,637 | 8.6 | 23.2 | 2.1 | 2,453 | 4,190 | – | 124 | 191 | 2.2 | 2,496 | 11,125 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 1608
  bar [1405.5, 1462.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,396–1,430 | 1,406 | 35.7 | 158 | 2.6 | 2,491 | 4,692 | – | 112 | 229 | 2.7 | 2,535 | 7,186 |
| Runwick PostgreSQL (fast worker) | 5 | 1,408–1,494 | 1,462 | 34.8 | 154 | 2.5 | 2,488 | 4,692 | – | 112 | 228 | 2.6 | 2,532 | 7,196 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 5844
  bar [5273.7, 5312.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 5,243–5,441 | 5,274 | 0.25 | 1,640 | 3,402 | – | 86.8 | 41.7 | 0.30 | 1,661 | 4,753 |
| Runwick PostgreSQL (fast worker) | 5 | 5,232–5,493 | 5,313 | 0.25 | 1,640 | 3,399 | – | 86.4 | 41.7 | 0.30 | 1,661 | 4,752 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 5564
  bar [4953.1, 5058.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 4,925–5,148 | 4,953 | 0.26 | 1,652 | 3,414 | – | 79.2 | 45.7 | 0.30 | 1,673 | 4,666 |
| Runwick PostgreSQL (fast worker) | 5 | 4,762–5,178 | 5,058 | 0.26 | 1,652 | 3,413 | – | 79.3 | 45.5 | 0.30 | 1,673 | 4,667 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 2449
  bar [1377.2, 2226.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,343–1,385 | 1,377 | 1,377 | 1,377 | 100 | 1.5 | 3,741 | 7,553 | – | 91.8 | 123 | 705 | 1.9 | 5,415 | 20,371 |
| Runwick PostgreSQL (fast worker) | 5 | 2,188–2,252 | 2,226 | 2,227 | 2,226 | 100 | 1.4 | 3,647 | 7,700 | – | 125 | 180 | 715 | 1.8 | 5,321 | 20,609 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 3031
  bar [2269.6, 2755.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,212–2,304 | 2,270 | 2,270 | 2,270 | 100 | 1.2 | 3,597 | 7,882 | – | 115 | 149 | 728 | 1.6 | 5,271 | 13,871 |
| Runwick PostgreSQL (fast worker) | 5 | 2,695–2,767 | 2,755 | 2,756 | 2,755 | 100 | 1.3 | 3,594 | 8,029 | – | 131 | 196 | 736 | 1.7 | 5,267 | 13,089 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 110
  bar [99.8, 99.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.8 | 55.7 | 90.5 | 100 | 37.3 | 126 | 38.6 | 591 | 7.9 | 7,743 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 99.8–99.9 | 99.8 | 61.1 | 125 | 100 | 35.7 | 131 | 36.2 | 594 | 7.5 | 7,641 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast"]
  y-axis "jobs/s" 0 --> 549
  bar [499.5, 498.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 500 | 32.3 | 505 | 100 | 85.2 | 142 | 161 | 780 | 5.1 | 6,880 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 499–499 | 499 | 65.1 | 400 | 100 | 69.8 | 141 | 125 | 791 | 4.1 | 6,389 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 544 → – | 1,605 → – | 1,406 → – | 5,274 → – | 4,953 → – | 1,377 → – | 2,270 → – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--combined-finish-claim`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 5,274 | 5,317 | 0.992 | 1.023, 1.012, 0.970, 1.007, 0.982 | 0.970–1.023 |
| Runwick PostgreSQL (fast worker) | normal bulk | 5,313 | 5,377 | 0.988 | 0.956, 1.021, 0.975, 1.007, 1.004 | 0.956–1.021 |
| Runwick PostgreSQL | normal bulk-100 | 4,953 | 5,036 | 0.984 | 0.951, 1.010, 0.992, 0.979, 1.022 | 0.951–1.022 |
| Runwick PostgreSQL (fast worker) | normal bulk-100 | 5,058 | 5,057 | 1.000 | 0.999, 0.985, 1.025, 1.024, 0.990 | 0.985–1.025 |
| Runwick PostgreSQL | normal drain-w16 | 1,377 | 1,410 | 0.977 | 0.976, 1.006, 0.982, 0.974, 0.973 | 0.973–1.006 |
| Runwick PostgreSQL (fast worker) | normal drain-w16 | 2,226 | 2,222 | 1.002 | 1.011, 1.009, 1.012, 1.001, 1.013 | 1.001–1.013 |
| Runwick PostgreSQL | normal drain-w64 | 2,270 | 2,237 | 1.014 | 1.017, 1.017, 1.011, 1.018, 1.016 | 1.011–1.018 |
| Runwick PostgreSQL (fast worker) | normal drain-w64 | 2,755 | 2,756 | 1.000 | 1.000, 0.993, 0.991, 1.008, 0.959 | 0.959–1.008 |
| Runwick PostgreSQL | normal enqueue-c1 | 544 | 550 | 0.989 | 1.022, 1.020, 1.008, 0.989, 0.960 | 0.960–1.022 |
| Runwick PostgreSQL (fast worker) | normal enqueue-c1 | 553 | 547 | 1.012 | 1.011, 1.016, 1.008, 1.015, 1.020 | 1.008–1.020 |
| Runwick PostgreSQL | normal enqueue-c16 | 1,605 | 1,626 | 0.987 | 1.040, 1.006, 0.983, 0.995, 0.979 | 0.979–1.040 |
| Runwick PostgreSQL (fast worker) | normal enqueue-c16 | 1,637 | 1,622 | 1.009 | 1.011, 0.985, 1.016, 1.009, 1.011 | 0.985–1.016 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,406 | 1,449 | 0.970 | 0.997, 0.990, 0.968, 0.981, 0.974 | 0.968–0.997 |
| Runwick PostgreSQL (fast worker) | normal enqueue-c64 | 1,462 | 1,418 | 1.032 | 1.021, 0.997, 1.044, 1.031, 1.000 | 0.997–1.044 |
| Runwick PostgreSQL | normal steady-100 | 99.8 | 99.9 | 0.999 | 1.000, 1.000, 0.999, 1.000, 1.000 | 0.999–1.000 |
| Runwick PostgreSQL (fast worker) | normal steady-100 | 99.8 | 99.8 | 1.000 | 1.001, 0.999, 1.000, 1.002, 1.000 | 0.999–1.002 |
| Runwick PostgreSQL | normal steady-500 | 500 | 499 | 1.000 | 1.000, 1.000, 1.001, 0.999, 1.000 | 0.999–1.001 |
| Runwick PostgreSQL (fast worker) | normal steady-500 | 499 | 499 | 1.000 | 1.000, 1.000, 1.000, 1.001, 0.999 | 0.999–1.001 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base, runwick-pg-fast, runwick-pg-fast@base | v0.1.5-230-g14e5f810 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-230-g14e5f810 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 14e5f810 |
| runwick-pg-fast--normal | runwick v0.1.5-230-g14e5f810 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 14e5f810 |
| runwick-pg-fast@base--normal | runwick v0.1.5-230-g14e5f810 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 14e5f810 |
| runwick-pg@base--normal | runwick v0.1.5-230-g14e5f810 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 14e5f810 |
| writefloor-pg--normal | writefloor-postgres | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 14e5f810 |
