# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg", "writefloor-redis"]
  y-axis "jobs/s" 0 --> 2732
  bar [2483.8, 1826.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 2,414–2,587 | 2,484 | 403 | – | – | 0.54 | 1,202 | – |
| Floor: one XADD (Redis AOF always) | 5 | 1,641–1,854 | 1,827 | 548 | – | – | 0.47 | – | 1.00 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg", "writefloor-redis"]
  y-axis "jobs/s" 0 --> 16778
  bar [11944.1, 15252.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 11,542–12,282 | 11,944 | 83.7 | – | – | 0.23 | 1,212 | – |
| Floor: one XADD (Redis AOF always) | 5 | 12,171–15,325 | 15,252 | 65.6 | – | – | 0.09 | – | 0.99 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 869
  bar [679, 790.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 668–687 | 679 | 1.3 | 2.5 | 2.0 | 2,456 | 4,080 | – | 78.9 | 51.2 | 2.4 | 2,663 | 23,947 |
| Runwick Redis | 5 | 687–799 | 790 | 1.2 | 1.8 | 1.5 | 2,576 | – | 21.0 | 90.3 | 29.4 | 1.8 | 2,645 | 7,911 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 3354
  bar [2032.7, 3048.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,991–2,050 | 2,033 | 6.8 | 19.2 | 1.7 | 2,449 | 4,197 | – | 113 | 199 | 1.8 | 2,491 | 11,026 |
| Runwick Redis | 5 | 2,676–3,074 | 3,049 | 4.9 | 7.9 | 0.71 | 2,224 | – | 21.0 | 129 | 69.4 | 0.78 | 2,228 | 4,233 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 3507
  bar [1869.1, 3188.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,808–1,944 | 1,869 | 26.6 | 123 | 1.9 | 2,483 | 4,674 | – | 110 | 226 | 2.0 | 2,527 | 7,162 |
| Runwick Redis | 5 | 3,122–3,210 | 3,188 | 19.0 | 38.2 | 0.70 | 2,213 | – | 21.0 | 127 | 76.4 | 0.78 | 2,218 | 5,071 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 7319
  bar [6499.2, 6653.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,282–6,634 | 6,499 | 0.19 | 1,639 | 3,402 | – | 76.0 | 44.0 | 0.23 | 1,660 | 4,749 |
| Runwick Redis | 5 | 6,472–6,720 | 6,653 | 0.22 | 1,566 | – | 3.2 | 86.9 | 53.7 | 0.27 | 1,568 | 3,477 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 7271
  bar [6555.1, 6609.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,481–6,674 | 6,555 | 0.20 | 1,653 | 3,415 | – | 78.3 | 48.9 | 0.24 | 1,674 | 4,669 |
| Runwick Redis | 5 | 6,356–6,748 | 6,610 | 0.22 | 1,565 | – | 3.2 | 86.6 | 54.4 | 0.27 | 1,568 | 3,462 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 1936
  bar [1586.0, 1759.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,550–1,657 | 1,586 | 1,586 | 1,586 | 100 | 1.3 | 3,734 | 7,702 | – | 88.4 | 121 | 720 | 1.6 | 5,407 | 21,205 |
| Runwick Redis | 5 | 1,740–1,781 | 1,760 | 1,760 | 1,760 | 100 | 0.93 | 3,905 | – | 13.4 | 87.0 | 68.8 | 167 | 1.2 | 5,675 | 9,398 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 2988
  bar [2641.3, 2716.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,594–2,679 | 2,641 | 2,642 | 2,641 | 100 | 0.99 | 3,595 | 7,995 | – | 108 | 150 | 729 | 1.3 | 5,268 | 13,028 |
| Runwick Redis | 5 | 2,698–2,729 | 2,716 | 2,716 | 2,716 | 100 | 0.68 | 3,662 | – | 9.0 | 93.2 | 72.1 | 168 | 0.97 | 5,431 | 7,735 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 110
  bar [99.9, 99.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.9 | 54.9 | 84.1 | 100 | 30.4 | 110 | 30.2 | 590 | 6.3 | 7,616 | dispatch → stored finish |
| Runwick Redis | 5 | 99.9–100 | 99.9 | 27.6 | 52.2 | 100 | 30.3 | 92.9 | 12.4 | 152 | 4.4 | 7,516 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "runwick-redis"]
  y-axis "jobs/s" 0 --> 550
  bar [499.5, 499.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 500 | 29.1 | 335 | 100 | 77.3 | 121 | 142 | 777 | 4.5 | 7,087 | dispatch → stored finish |
| Runwick Redis | 5 | 500–500 | 500 | 5.7 | 57.0 | 100 | 90.1 | 103 | 62.6 | 165 | 3.1 | 8,074 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 679 → – | 2,033 → – | 1,869 → – | 6,499 → – | 6,555 → – | 1,586 → – | 2,641 → – |
| Redis | 790 → – | 3,049 → – | 3,188 → – | 6,653 → – | 6,610 → – | 1,760 → – | 2,716 → – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 6,499 | 6,374 | 1.020 | 1.030, 1.023, 1.007, 0.971, 1.033 | 0.971–1.033 |
| Runwick Redis | normal bulk | 6,653 | 6,574 | 1.012 | 0.985, 0.955, 1.007, 1.028, 1.032 | 0.955–1.032 |
| Runwick PostgreSQL | normal bulk-100 | 6,555 | 6,343 | 1.033 | 1.001, 1.036, 1.022, 1.063, 1.017 | 1.001–1.063 |
| Runwick Redis | normal bulk-100 | 6,610 | 6,630 | 0.997 | 0.948, 0.976, 1.018, 0.973, 1.031 | 0.948–1.031 |
| Runwick PostgreSQL | normal drain-w16 | 1,586 | 1,626 | 0.975 | 0.967, 0.988, 0.997, 1.003, 0.996 | 0.967–1.003 |
| Runwick Redis | normal drain-w16 | 1,760 | 1,764 | 0.997 | 1.002, 1.005, 1.002, 0.986, 1.001 | 0.986–1.005 |
| Runwick PostgreSQL | normal drain-w64 | 2,641 | 2,601 | 1.015 | 1.011, 1.032, 1.055, 1.006, 1.003 | 1.003–1.055 |
| Runwick Redis | normal drain-w64 | 2,716 | 2,748 | 0.988 | 0.981, 0.989, 1.000, 0.983, 0.985 | 0.981–1.000 |
| Runwick PostgreSQL | normal enqueue-c1 | 679 | 667 | 1.018 | 1.031, 1.001, 1.079, 1.011, 1.006 | 1.001–1.079 |
| Runwick Redis | normal enqueue-c1 | 790 | 799 | 0.989 | 0.856, 1.000, 0.999, 1.029, 0.977 | 0.856–1.029 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,033 | 2,010 | 1.011 | 1.014, 0.994, 0.984, 1.030, 1.014 | 0.984–1.030 |
| Runwick Redis | normal enqueue-c16 | 3,049 | 3,077 | 0.991 | 0.883, 0.991, 0.999, 1.024, 0.991 | 0.883–1.024 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,869 | 1,821 | 1.027 | 1.063, 1.026, 0.993, 1.023, 0.979 | 0.979–1.063 |
| Runwick Redis | normal enqueue-c64 | 3,188 | 3,212 | 0.993 | 0.965, 1.007, 0.993, 1.013, 0.993 | 0.965–1.013 |
| Runwick PostgreSQL | normal steady-100 | 99.9 | 99.9 | 1.000 | 0.999, 0.999, 1.001, 1.001, 1.000 | 0.999–1.001 |
| Runwick Redis | normal steady-100 | 99.9 | 100 | 0.999 | 0.999, 1.000, 1.000, 0.999, 0.999 | 0.999–1.000 |
| Runwick PostgreSQL | normal steady-500 | 500 | 500 | 1.000 | 1.000, 1.000, 0.999, 1.000, 0.999 | 0.999–1.000 |
| Runwick Redis | normal steady-500 | 500 | 500 | 1.000 | 1.000, 1.000, 1.000, 1.000, 1.000 | 1.000–1.000 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-286-g8f288dd5 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-286-g8f288dd5 | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-286-g8f288dd5 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 8f288dd5 |
| runwick-pg@base--normal | runwick v0.1.5-285-g3555ca9e | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 3555ca9e |
| runwick-redis--normal | runwick v0.1.5-286-g8f288dd5 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 8f288dd5 |
| runwick-redis@base--normal | runwick v0.1.5-285-g3555ca9e | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 3555ca9e |
| writefloor-pg--normal | writefloor-postgres | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 8f288dd5 |
| writefloor-redis--normal | writefloor-redis | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 8f288dd5 |
