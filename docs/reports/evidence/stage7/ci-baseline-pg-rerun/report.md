# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 4653
  bar [4229.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 4,058–4,293 | 4,230 | 236 | – | – | 0.38 | 1,198 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 16128
  bar [14661.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 14,081–15,893 | 14,662 | 68.2 | – | – | 0.19 | 1,213 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 2467
  bar [524.8, 524.8, 2242.9, 1327.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 514–529 | 525 | 1.8 | 4.2 | 2.7 | 3,432 | 4,160 | – | 81.6 | 52.3 | 3.2 | 4,459 | 49,082 |
| Runwick PostgreSQL (fast worker) | 5 | 496–528 | 525 | 1.8 | 4.4 | 2.7 | 3,432 | 4,160 | – | 82.7 | 51.9 | 3.2 | 4,460 | 49,066 |
| River (Go, PG) | 5 | 2,194–2,300 | 2,243 | 0.45 | 0.60 | 0.21 | 3,296 | 1,830 | – | 39.2 | 54.4 | 0.45 | 3,319 | 24,990 |
| pg-boss (Node, PG) | 5 | 1,314–1,334 | 1,327 | 0.75 | 1.1 | 0.71 | 4,608 | 1,689 | – | 27.8 | 70.9 | 0.85 | 4,649 | 25,047 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9521
  bar [1399.3, 1419.8, 8655.8, 4569.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,355–1,458 | 1,399 | 10.2 | 27.1 | 2.5 | 3,428 | 4,282 | – | 123 | 205 | 2.6 | 3,635 | 26,717 |
| Runwick PostgreSQL (fast worker) | 5 | 1,340–1,468 | 1,420 | 10.2 | 27.0 | 2.5 | 3,427 | 4,284 | – | 125 | 203 | 2.6 | 3,633 | 26,675 |
| River (Go, PG) | 5 | 7,737–8,745 | 8,656 | 1.7 | 3.9 | 0.34 | 3,311 | 1,838 | – | 85.6 | 199 | 0.35 | 3,315 | 18,647 |
| pg-boss (Node, PG) | 5 | 4,460–4,580 | 4,570 | 3.3 | 7.7 | 0.76 | 4,616 | 1,790 | – | 48.6 | 275 | 0.79 | 4,625 | 16,738 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9805
  bar [1157.5, 1146.6, 8913.8, 4143.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,107–1,164 | 1,158 | 45.5 | 200 | 3.2 | 3,481 | 4,815 | – | 107 | 238 | 3.3 | 3,688 | 17,329 |
| Runwick PostgreSQL (fast worker) | 5 | 1,098–1,168 | 1,147 | 45.8 | 211 | 3.2 | 3,481 | 4,810 | – | 106 | 240 | 3.3 | 3,689 | 17,334 |
| River (Go, PG) | 5 | 8,828–8,979 | 8,914 | 6.9 | 11.2 | 0.34 | 3,311 | 1,839 | – | 90.5 | 210 | 0.36 | 3,317 | 10,741 |
| pg-boss (Node, PG) | 5 | 4,080–4,377 | 4,143 | 12.6 | 56.9 | 0.87 | 4,626 | 1,926 | – | 48.2 | 294 | 0.90 | 4,636 | 7,237 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 56467
  bar [6946.4, 6754.8, 51333.8, 41723.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,771–7,001 | 6,946 | 0.20 | 1,643 | 3,400 | – | 87.7 | 41.8 | 0.25 | 1,746 | 11,309 |
| Runwick PostgreSQL (fast worker) | 5 | 6,606–7,049 | 6,755 | 0.20 | 1,643 | 3,400 | – | 88.2 | 40.0 | 0.26 | 1,745 | 11,316 |
| River (Go, PG) | 5 | 47,614–52,551 | 51,334 | 0.03 | 2,316 | 1,793 | – | 51.8 | 76.1 | 0.03 | 2,317 | 5,784 |
| pg-boss (Node, PG) | 5 | 40,664–44,388 | 41,723 | 0.03 | 1,005 | 1,601 | – | 35.4 | 77.4 | 0.04 | 1,061 | 5,551 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 47453
  bar [6462.6, 6371.1, 43139.5, 35917.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 6,273–6,715 | 6,463 | 0.20 | 1,649 | 3,427 | – | 78.5 | 44.7 | 0.25 | 1,751 | 7,812 |
| Runwick PostgreSQL (fast worker) | 5 | 6,276–6,572 | 6,371 | 0.20 | 1,649 | 3,425 | – | 78.1 | 44.4 | 0.25 | 1,752 | 7,808 |
| River (Go, PG) | 5 | 42,782–43,219 | 43,140 | 0.03 | 2,310 | 1,784 | – | 68.1 | 68.0 | 0.04 | 2,324 | 4,255 |
| pg-boss (Node, PG) | 5 | 34,629–37,844 | 35,917 | 0.03 | 1,080 | 1,590 | – | 32.8 | 73.4 | 0.04 | 1,088 | 3,895 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 8617
  bar [1841.3, 3131.4, 7833.4, 5906.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,826–1,941 | 1,841 | 1,841 | 1,841 | 100 | 1.2 | 3,726 | 7,630 | – | 100 | 120 | 710 | 1.5 | 5,482 | 42,137 |
| Runwick PostgreSQL (fast worker) | 5 | 3,063–3,145 | 3,131 | 3,132 | 3,131 | 100 | 1.0 | 3,639 | 7,835 | – | 126 | 176 | 725 | 1.4 | 5,395 | 41,179 |
| River (Go, PG) | 5 | 7,832–8,472 | 7,833 | – | 7,833 | 100 | 0.12 | 2,634 | 3,989 | – | 42.3 | 53.3 | 352 | 0.14 | 3,776 | 19,773 |
| pg-boss (Node, PG) | 5 | 5,769–6,114 | 5,907 | – | 5,907 | 100 | 0.18 | 1,762 | 3,031 | – | 29.6 | 76.7 | 348 | 0.22 | 2,822 | 16,867 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9823
  bar [2950.3, 3689.4, 33.3, 8930.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,915–3,060 | 2,950 | 2,950 | 2,950 | 100 | 0.88 | 3,595 | 7,997 | – | 116 | 139 | 728 | 1.2 | 5,351 | 25,997 |
| Runwick PostgreSQL (fast worker) | 5 | 3,600–3,789 | 3,689 | 3,690 | 3,689 | 100 | 0.96 | 3,593 | 8,156 | – | 132 | 185 | 733 | 1.3 | 5,348 | 26,221 |
| River (Go, PG) | 5 | 33.3–19,641 | 33.3 | – | 33.3 | 100 | 0.24 | 2,643 | 4,125 | – | 0.50 | 0.40 | 394 | 0.25 | 3,785 | 26,010 |
| pg-boss (Node, PG) | 5 | 8,584–9,355 | 8,930 | – | 8,930 | 100 | 0.12 | 1,581 | 3,137 | – | 31.7 | 78.6 | 360 | 0.16 | 2,640 | 10,514 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 110
  bar [99.8, 99.8, 99.8, 99.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.8 | 55.1 | 82.3 | 100 | 35.5 | 115 | 35.5 | 590 | 7.4 | 9,182 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 99.8–99.9 | 99.8 | 59.5 | 119 | 100 | 34.5 | 131 | 34.5 | 592 | 7.1 | 9,169 | dispatch → stored finish |
| River (Go, PG) | 5 | 99.8–99.9 | 99.8 | 125 | 245 | 100 | 7.7 | 17.3 | 6.9 | 383 | 1.5 | 6,797 | insert → completion event |
| pg-boss (Node, PG) | 5 | 99.8–100.0 | 99.8 | 253 | 501 | 100 | 4.9 | 87.8 | 8.4 | 345 | 1.3 | 6,257 | created → handler return |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "runwick-pg-fast", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 549
  bar [499.5, 499.3, 499.2, 491.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 500 | 32.4 | 376 | 100 | 85.4 | 139 | 152 | 804 | 4.9 | 8,047 | dispatch → stored finish |
| Runwick PostgreSQL (fast worker) | 5 | 499–500 | 499 | 64.0 | 303 | 100 | 69.2 | 148 | 117 | 813 | 3.9 | 7,413 | dispatch → stored finish |
| River (Go, PG) | 5 | 499–499 | 499 | 82.7 | 216 | 100 | 27.2 | 17.6 | 27.1 | 350 | 1.1 | 6,737 | insert → completion event |
| pg-boss (Node, PG) | 5 | 491–499 | 492 | 259 | 504 | 100 | 9.0 | 142 | 30.1 | 346 | 0.79 | 6,167 | created → handler return |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 525 → 2,019 (River) | 1,399 → 7,790 (River) | 1,158 → 8,022 (River) | 6,946 → 46,200 (River) | 6,463 → 38,826 (River) | 1,841 → 7,050 (River) | 2,950 → 8,037 (pg-boss) |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| PostgreSQL | 495 | 236 | 259 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg-fast, river, pgboss | v0.1.5-172-gcd26eb10 | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| pgboss--normal | pg-boss 12.38.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cd26eb10 |
| river--normal | river v0.50.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cd26eb10 |
| runwick-pg--normal | runwick v0.1.5-172-gcd26eb10 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cd26eb10 |
| runwick-pg-fast--normal | runwick v0.1.5-172-gcd26eb10 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cd26eb10 |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cd26eb10 |
