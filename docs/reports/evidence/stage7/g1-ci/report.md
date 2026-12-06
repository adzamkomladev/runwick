# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 3913
  bar [3557.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 3,474–3,961 | 3,558 | 281 | – | – | 0.44 | 1,196 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 15975
  bar [14522.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 13,495–15,882 | 14,523 | 68.9 | – | – | 0.18 | 1,212 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 2442
  bar [979.1, 2220.3, 1600.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 953–1,052 | 979 | 0.82 | 2.1 | 1.3 | 2,455 | 4,081 | – | 78.1 | 48.0 | 1.6 | 2,661 | 23,947 |
| River (Go, PG) | 5 | 1,858–2,304 | 2,220 | 0.42 | 0.72 | 0.17 | 3,296 | 1,824 | – | 30.0 | 44.0 | 0.36 | 3,320 | 12,495 |
| pg-boss (Node, PG) | 5 | 1,512–1,743 | 1,601 | 0.62 | 0.96 | 0.54 | 4,603 | 1,690 | – | 26.1 | 66.0 | 0.69 | 4,649 | 12,524 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9344
  bar [2603.4, 8494.6, 5127.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,356–2,930 | 2,603 | 5.3 | 16.0 | 1.3 | 2,447 | 4,198 | – | 109 | 188 | 1.3 | 2,489 | 10,963 |
| River (Go, PG) | 5 | 7,446–8,723 | 8,495 | 1.6 | 3.9 | 0.29 | 3,311 | 1,838 | – | 77.9 | 153 | 0.30 | 3,315 | 8,878 |
| pg-boss (Node, PG) | 5 | 4,616–5,949 | 5,127 | 2.8 | 7.0 | 0.62 | 4,615 | 1,797 | – | 48.3 | 243 | 0.66 | 4,625 | 8,086 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9783
  bar [2127.8, 8894.0, 4636.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,109–2,261 | 2,128 | 23.1 | 116 | 1.6 | 2,481 | 4,695 | – | 97.6 | 226 | 1.7 | 2,525 | 7,239 |
| River (Go, PG) | 5 | 7,747–9,330 | 8,894 | 6.7 | 16.7 | 0.29 | 3,312 | 1,839 | – | 82.1 | 168 | 0.30 | 3,317 | 5,090 |
| pg-boss (Node, PG) | 5 | 4,077–5,237 | 4,637 | 10.9 | 48.2 | 0.75 | 4,626 | 1,923 | – | 50.0 | 278 | 0.79 | 4,636 | 3,635 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 52543
  bar [8627.5, 47766.2, 37616.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 7,629–9,026 | 8,628 | 0.15 | 1,638 | 3,408 | – | 77.4 | 46.0 | 0.18 | 1,659 | 4,757 |
| River (Go, PG) | 5 | 44,843–48,743 | 47,766 | 0.02 | 2,316 | 1,793 | – | 43.4 | 69.2 | 0.03 | 2,318 | 2,892 |
| pg-boss (Node, PG) | 5 | 36,114–42,859 | 37,616 | 0.02 | 1,004 | 1,601 | – | 29.9 | 76.8 | 0.04 | 1,061 | 2,775 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 52750
  bar [8599.5, 47954.5, 37791.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,996–9,427 | 8,600 | 0.15 | 1,652 | 3,413 | – | 76.5 | 48.5 | 0.18 | 1,673 | 4,667 |
| River (Go, PG) | 5 | 43,210–48,482 | 47,954 | 0.03 | 2,311 | 1,784 | – | 59.5 | 65.3 | 0.03 | 2,324 | 2,127 |
| pg-boss (Node, PG) | 5 | 35,753–47,051 | 37,792 | 0.03 | 1,074 | 1,589 | – | 30.9 | 72.0 | 0.04 | 1,088 | 1,948 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 8769
  bar [1985.5, 7971.7, 6193.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,777–2,157 | 1,986 | 1,986 | 1,986 | 100 | 1.00 | 3,727 | 7,644 | – | 90.5 | 118 | 695 | 1.2 | 5,399 | 20,211 |
| River (Go, PG) | 5 | 7,520–8,128 | 7,972 | – | 7,972 | 100 | 0.10 | 2,630 | 3,984 | – | 35.2 | 45.3 | 346 | 0.12 | 3,772 | 9,863 |
| pg-boss (Node, PG) | 5 | 5,023–6,711 | 6,193 | – | 6,193 | 100 | 0.15 | 1,764 | 3,027 | – | 27.4 | 68.5 | 341 | 0.20 | 2,824 | 8,431 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 11479
  bar [3417.6, 33.3, 10435.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,806–3,628 | 3,418 | 3,419 | 3,418 | 100 | 0.76 | 3,595 | 7,981 | – | 106 | 144 | 729 | 0.99 | 5,266 | 12,912 |
| River (Go, PG) | 5 | 33.3–18,421 | 33.3 | – | 33.3 | 100 | 0.18 | 2,641 | 4,118 | – | 0.40 | 0.30 | 397 | 0.20 | 3,782 | 14,656 |
| pg-boss (Node, PG) | 5 | 7,481–12,343 | 10,435 | – | 10,435 | 100 | 0.11 | 1,581 | 3,133 | – | 31.8 | 76.6 | 366 | 0.15 | 2,644 | 5,256 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 110
  bar [99.9, 99.8, 99.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.9 | 54.2 | 79.9 | 100 | 27.7 | 129 | 22.5 | 595 | 5.2 | 7,560 | dispatch → stored finish |
| River (Go, PG) | 5 | 99.8–99.9 | 99.8 | 125 | 245 | 100 | 6.1 | 17.3 | 6.0 | 382 | 1.2 | 6,805 | insert → completion event |
| pg-boss (Node, PG) | 5 | 98.3–99.8 | 99.8 | 253 | 500 | 100 | 3.2 | 88.8 | 6.8 | 344 | 1.0 | 6,259 | created → handler return |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 550
  bar [499.6, 499.3, 499.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 500 | 34.6 | 169 | 100 | 66.9 | 150 | 103 | 766 | 3.5 | 6,870 | dispatch → stored finish |
| River (Go, PG) | 5 | 498–499 | 499 | 83.3 | 220 | 100 | 21.8 | 17.6 | 22.5 | 362 | 0.89 | 6,748 | insert → completion event |
| pg-boss (Node, PG) | 5 | 499–499 | 499 | 258 | 504 | 100 | 7.9 | 140 | 25.0 | 346 | 0.67 | 6,167 | created → handler return |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 979 → 1,998 (River) | 2,603 → 7,645 (River) | 2,128 → 8,005 (River) | 8,628 → 42,990 (River) | 8,600 → 43,159 (River) | 1,986 → 7,175 (River) | 3,418 → 9,392 (pg-boss) |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| PostgreSQL | 500 | 281 | 219 |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 8,628 | 7,676 | 1.124 | 1.247, 1.201, 1.111, 0.994, 1.150 | 0.994–1.247 |
| Runwick PostgreSQL | normal bulk-100 | 8,600 | 7,504 | 1.146 | 1.322, 1.182, 1.120, 0.882, 1.239 | 0.882–1.322 |
| Runwick PostgreSQL | normal drain-w16 | 1,986 | 1,942 | 1.023 | 1.214, 1.108, 1.039, 0.896, 1.071 | 0.896–1.214 |
| Runwick PostgreSQL | normal drain-w64 | 3,418 | 3,361 | 1.017 | 1.122, 1.045, 1.021, 0.794, 1.034 | 0.794–1.122 |
| Runwick PostgreSQL | normal enqueue-c1 | 979 | 530 | 1.846 | 2.064, 1.846, 1.679, 1.687, 3.383 | 1.679–3.383 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,603 | 1,336 | 1.948 | 1.856, 1.986, 1.747, 1.620, 1.764 | 1.620–1.986 |
| Runwick PostgreSQL | normal enqueue-c64 | 2,128 | 1,162 | 1.831 | 2.041, 1.815, 1.736, 1.628, 1.840 | 1.628–2.041 |
| Runwick PostgreSQL | normal steady-100 | 99.9 | 99.9 | 1.000 | 1.000, 1.000, 0.999, 1.000, 1.000 | 0.999–1.000 |
| Runwick PostgreSQL | normal steady-500 | 500 | 500 | 1.000 | 1.000, 1.000, 1.000, 1.000, 1.000 | 1.000–1.000 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base, river, pgboss | v0.1.5-238-gd8a7ef15 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| pgboss--normal | pg-boss 12.38.0 | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | d8a7ef15 |
| river--normal | river v0.50.0 | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | d8a7ef15 |
| runwick-pg--normal | runwick v0.1.5-238-gd8a7ef15 | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | d8a7ef15 |
| runwick-pg@base--normal | runwick v0.1.5-172-gcd26eb10 | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cd26eb10 |
| writefloor-pg--normal | writefloor-postgres | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | d8a7ef15 |
