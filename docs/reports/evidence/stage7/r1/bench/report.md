# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 4947
  bar [4497]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 4,212–4,623 | 4,497 | 222 | – | – | 0.31 | – | 0.99 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 42425
  bar [38567.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 33,262–39,846 | 38,568 | 25.9 | – | – | 0.05 | – | 0.98 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 3670
  bar [1356, 2855.9, 2599.6, 3336.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 1,336–1,387 | 1,356 | 0.69 | 1.0 | 0.85 | 2,576 | – | 21.0 | 86.2 | 29.6 | 1.1 | 2,645 | 15,847 |
| Wolverine (.NET, Redis) | 5 | 2,845–2,912 | 2,856 | 0.33 | 0.54 | 0.39 | 1,964 | – | 1.00 | 60.5 | 6.3 | 0.82 | 1,977 | 11,727 |
| BullMQ .NET (Redis) | 5 | 2,542–2,621 | 2,600 | 0.36 | 0.55 | 0.45 | 1,597 | – | 9.0 | 97.0 | 24.8 | 0.58 | 1,606 | 11,452 |
| BullMQ (Node, Redis) | 5 | 3,200–3,388 | 3,336 | 0.28 | 0.55 | 0.21 | 1,567 | – | 9.0 | 52.8 | 30.7 | 0.30 | 1,579 | 11,440 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 20659
  bar [4913.5, 18781.1, 10174.1, 15596.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 4,715–5,005 | 4,914 | 3.0 | 5.3 | 0.46 | 2,228 | – | 21.0 | 132 | 72.4 | 0.52 | 2,232 | 8,486 |
| Wolverine (.NET, Redis) | 5 | 18,524–19,317 | 18,781 | 0.73 | 3.1 | 0.14 | 1,824 | – | 1.00 | 67.8 | 8.6 | 0.22 | 1,831 | 5,158 |
| BullMQ .NET (Redis) | 5 | 10,165–10,541 | 10,174 | 1.6 | 2.9 | 0.18 | 1,474 | – | 9.0 | 129 | 46.2 | 0.20 | 1,476 | 4,487 |
| BullMQ (Node, Redis) | 5 | 14,963–15,961 | 15,596 | 0.93 | 2.2 | 0.09 | 1,505 | – | 9.0 | 80.7 | 62.8 | 0.11 | 1,508 | 4,334 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 30305
  bar [5129.2, 27549.9, 17458.8, 20522.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 4,928–5,166 | 5,129 | 11.9 | 19.3 | 0.46 | 2,217 | – | 21.0 | 128 | 81.0 | 0.52 | 2,221 | 10,233 |
| Wolverine (.NET, Redis) | 5 | 27,142–28,567 | 27,550 | 2.0 | 6.4 | 0.10 | 1,795 | – | 1.00 | 45.9 | 6.6 | 0.16 | 1,806 | 4,261 |
| BullMQ .NET (Redis) | 5 | 17,202–17,662 | 17,459 | 3.2 | 6.8 | 0.14 | 1,458 | – | 9.0 | 148 | 60.9 | 0.16 | 1,459 | 3,585 |
| BullMQ (Node, Redis) | 5 | 18,482–20,693 | 20,522 | 2.9 | 7.2 | 0.09 | 1,493 | – | 9.0 | 94.6 | 70.7 | 0.10 | 1,495 | 3,516 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 19790
  bar [8985.3, 14844.5, 17991]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 8,916–9,188 | 8,985 | 0.15 | 1,563 | – | 3.2 | 75.1 | 52.7 | 0.18 | 1,566 | 6,944 |
| BullMQ .NET (Redis) | 5 | 14,551–15,191 | 14,844 | 0.17 | 1,531 | – | 9.0 | 170 | 62.3 | 0.18 | 1,532 | 3,542 |
| BullMQ (Node, Redis) | 5 | 17,741–18,296 | 17,991 | 0.07 | 1,430 | – | 9.0 | 60.6 | 61.1 | 0.08 | 1,430 | 3,436 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 19194
  bar [9017.7, 13784.7, 17449.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 8,837–9,110 | 9,018 | 0.15 | 1,564 | – | 3.2 | 76.1 | 52.4 | 0.18 | 1,566 | 6,963 |
| BullMQ .NET (Redis) | 5 | 13,238–14,018 | 13,785 | 0.16 | 1,563 | – | 9.0 | 146 | 62.6 | 0.17 | 1,564 | 4,110 |
| BullMQ (Node, Redis) | 5 | 16,984–17,974 | 17,449 | 0.07 | 1,430 | – | 9.0 | 57.5 | 66.2 | 0.08 | 1,431 | 3,888 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 10256
  bar [2717.8, 7736.9, 7473.8, 9324.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,676–2,756 | 2,718 | 2,718 | 2,718 | 100 | 0.71 | 3,907 | – | 13.5 | 100 | 72.4 | 168 | 0.90 | 5,674 | 18,807 |
| Wolverine (.NET, Redis) | 5 | 7,386–8,003 | 7,737 | 11,862 | 7,737 | 100 | 0.30 | 1,882 | – | 1.1 | 102 | 12.7 | 83.0 | 0.50 | 3,713 | 8,240 |
| BullMQ .NET (Redis) | 5 | 7,102–7,883 | 7,474 | – | 7,474 | 100 | 0.28 | 2,031 | – | 27.9 | 142 | 71.8 | 79.8 | 0.45 | 3,568 | 7,450 |
| BullMQ (Node, Redis) | 5 | 8,662–9,524 | 9,324 | – | 9,324 | 100 | 0.16 | 2,061 | – | 27.9 | 59.9 | 78.6 | 88.3 | 0.23 | 3,495 | 7,252 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 12202
  bar [4021.7, 9685.2, 9090.9, 11092.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,958–4,027 | 4,022 | 4,022 | 4,022 | 100 | 0.49 | 3,664 | – | 9.1 | 93.8 | 75.5 | 167 | 0.68 | 5,432 | 15,647 |
| Wolverine (.NET, Redis) | 5 | 8,901–9,847 | 9,685 | 18,815 | 9,685 | 100 | 0.24 | 1,856 | – | 1.1 | 85.9 | 9.5 | 88.5 | 0.45 | 3,685 | 6,371 |
| BullMQ .NET (Redis) | 5 | 8,006–9,368 | 9,091 | – | 9,091 | 100 | 0.23 | 2,009 | – | 27.9 | 142 | 73.0 | 100 | 0.40 | 3,525 | 6,567 |
| BullMQ (Node, Redis) | 5 | 10,730–11,280 | 11,093 | – | 11,093 | 100 | 0.15 | 2,046 | – | 27.9 | 64.5 | 82.4 | 98.0 | 0.22 | 3,479 | 6,393 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 110
  bar [99.9, 99.1, 100, 100]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 99.9–100 | 99.9 | 26.3 | 51.3 | 100 | 21.7 | 93.0 | 8.3 | 151 | 3.1 | 7,468 | dispatch → stored finish |
| Wolverine (.NET, Redis) | 5 | 99.0–99.2 | 99.1 | 490 | 985 | 100 | 14.4 | 225 | 1.7 | 88.5 | 1.9 | 3,960 | send → handler return |
| BullMQ .NET (Redis) | 5 | 100–100 | 100 | 2.0 | 3.0 | 100 | 19.1 | 73.5 | 6.7 | 55.2 | 2.6 | 6,033 | add → completed event |
| BullMQ (Node, Redis) | 5 | 100–100 | 100 | 2.0 | 3.0 | 100 | 7.9 | 131 | 6.6 | 55.3 | 1.5 | 6,018 | add → completed event |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 550
  bar [499.7, 485.6, 499.8, 499.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 499–500 | 500 | 20.8 | 47.3 | 100 | 49.7 | 101 | 30.9 | 159 | 1.6 | 6,796 | dispatch → stored finish |
| Wolverine (.NET, Redis) | 5 | 485–486 | 486 | 497 | 991 | 100 | 28.1 | 238 | 4.6 | 70.8 | 0.77 | 3,887 | send → handler return |
| BullMQ .NET (Redis) | 5 | 500–500 | 500 | 1.0 | 2.0 | 100 | 70.5 | 86.5 | 25.3 | 73.7 | 2.0 | 5,845 | add → completed event |
| BullMQ (Node, Redis) | 5 | 500–500 | 500 | 1.0 | 2.0 | 100 | 19.0 | 133 | 21.3 | 74.1 | 0.82 | 5,680 | add → completed event |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | 1,356 → 3,003 (BullMQ) | 4,914 → 16,903 (Wolverine) | 5,129 → 24,795 (Wolverine) | 8,985 → 16,192 (BullMQ) | 9,018 → 15,704 (BullMQ) | 2,718 → 8,392 (BullMQ) | 4,022 → 9,983 (BullMQ) |
| SQLite | – | – | – | – | – | – | – |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| Redis | 333 | 222 | 111 |

**Not applicable:** wolverine-redis bulk, wolverine-redis bulk-100 (no bulk-enqueue API).

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, wolverine-redis, bullmq-dotnet-redis, bullmq | v0.1.5-276-gf38a61c3 | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| bullmq--normal | bullmq 6.7.2 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | f38a61c3 |
| bullmq-dotnet-redis--normal | bullmq-dotnet 1.3.7 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | f38a61c3 |
| runwick-redis--normal | runwick v0.1.5-276-gf38a61c3 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | f38a61c3 |
| wolverine-redis--normal | wolverine 6.65.1 (redis) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | f38a61c3 |
| writefloor-redis--normal | writefloor-redis | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | f38a61c3 |
