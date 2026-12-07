# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 3173
  bar [2884.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 2,776–3,153 | 2,884 | 347 | – | – | 0.36 | – | 0.99 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 27302
  bar [24820.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 19,887–26,914 | 24,820 | 40.3 | – | – | 0.06 | – | 0.98 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 2408
  bar [1378.6, 2189.4, 1887.2, 1634.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 1,044–1,477 | 1,379 | 0.64 | 0.98 | 0.75 | 2,576 | – | 21.0 | 84.5 | 25.1 | 0.95 | 2,645 | 7,905 |
| Wolverine (.NET, Redis) | 5 | 846–2,321 | 2,189 | 0.41 | 1.7 | 0.40 | 1,962 | – | 1.00 | 68.5 | 8.0 | 0.76 | 1,978 | 5,865 |
| BullMQ .NET (Redis) | 5 | 1,532–2,245 | 1,887 | 0.47 | 1.6 | 0.58 | 1,598 | – | 9.0 | 88.7 | 21.0 | 0.69 | 1,606 | 5,726 |
| BullMQ (Node, Redis) | 5 | 942–2,633 | 1,634 | 0.47 | 3.4 | 0.33 | 1,553 | – | 9.0 | 39.9 | 24.2 | 0.46 | 1,579 | 5,720 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 20234
  bar [5238, 18394.8, 11153, 8660.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 4,452–5,998 | 5,238 | 2.7 | 6.0 | 0.36 | 2,225 | – | 21.0 | 124 | 65.1 | 0.41 | 2,229 | 4,236 |
| Wolverine (.NET, Redis) | 5 | 7,827–19,074 | 18,395 | 0.77 | 2.7 | 0.11 | 1,819 | – | 1.00 | 46.5 | 5.5 | 0.18 | 1,827 | 2,367 |
| BullMQ .NET (Redis) | 5 | 8,570–11,710 | 11,153 | 1.3 | 3.0 | 0.17 | 1,479 | – | 9.0 | 132 | 42.2 | 0.19 | 1,480 | 2,236 |
| BullMQ (Node, Redis) | 5 | 7,370–14,173 | 8,660 | 1.4 | 7.4 | 0.13 | 1,503 | – | 9.0 | 66.0 | 49.4 | 0.14 | 1,506 | 2,177 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 25333
  bar [5413.4, 23029.6, 18599.2, 15144.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 4,741–6,186 | 5,413 | 10.1 | 27.6 | 0.38 | 2,212 | – | 21.0 | 120 | 73.8 | 0.43 | 2,216 | 5,094 |
| Wolverine (.NET, Redis) | 5 | 15,488–25,858 | 23,030 | 2.6 | 5.5 | 0.09 | 1,795 | – | 0.99 | 69.8 | 8.1 | 0.17 | 1,810 | 2,128 |
| BullMQ .NET (Redis) | 5 | 14,283–21,177 | 18,599 | 2.9 | 6.7 | 0.12 | 1,459 | – | 9.0 | 139 | 53.2 | 0.14 | 1,461 | 1,773 |
| BullMQ (Node, Redis) | 5 | 13,142–23,444 | 15,145 | 3.6 | 9.0 | 0.11 | 1,485 | – | 9.0 | 97.4 | 63.2 | 0.13 | 1,491 | 1,763 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 19186
  bar [10968, 15231.1, 17441.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 9,684–12,157 | 10,968 | 0.12 | 1,569 | – | 3.2 | 78.1 | 50.9 | 0.15 | 1,572 | 3,472 |
| BullMQ .NET (Redis) | 5 | 14,451–18,696 | 15,231 | 0.14 | 1,521 | – | 9.0 | 159 | 57.9 | 0.15 | 1,522 | 1,769 |
| BullMQ (Node, Redis) | 5 | 14,168–23,744 | 17,442 | 0.07 | 1,429 | – | 9.0 | 64.3 | 54.4 | 0.08 | 1,430 | 1,703 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 17399
  bar [11428.9, 13622.6, 15817.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 9,461–12,425 | 11,429 | 0.12 | 1,570 | – | 3.2 | 77.8 | 51.2 | 0.15 | 1,573 | 3,472 |
| BullMQ .NET (Redis) | 5 | 11,952–16,017 | 13,623 | 0.14 | 1,597 | – | 9.0 | 140 | 49.6 | 0.16 | 1,598 | 2,021 |
| BullMQ (Node, Redis) | 5 | 11,508–22,767 | 15,818 | 0.07 | 1,430 | – | 9.0 | 57.8 | 56.2 | 0.08 | 1,431 | 1,946 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 8400
  bar [2861.2, 6749.9, 7636.5, 6398.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,345–2,978 | 2,861 | 2,862 | 2,861 | 100 | 0.65 | 3,912 | – | 13.4 | 106 | 64.0 | 164 | 0.82 | 5,686 | 9,421 |
| Wolverine (.NET, Redis) | 5 | 6,572–8,909 | 6,750 | 12,674 | 6,750 | 100 | 0.26 | 1,885 | – | 1.1 | 80.4 | 9.7 | 83.7 | 0.43 | 3,710 | 3,661 |
| BullMQ .NET (Redis) | 5 | 5,539–8,485 | 7,636 | – | 7,636 | 100 | 0.27 | 2,033 | – | 27.9 | 132 | 61.9 | 84.2 | 0.40 | 3,585 | 3,737 |
| BullMQ (Node, Redis) | 5 | 5,613–9,569 | 6,398 | – | 6,398 | 100 | 0.14 | 2,062 | – | 27.9 | 56.5 | 62.4 | 96.3 | 0.21 | 3,496 | 3,627 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 13530
  bar [4674.0, 11396.0, 9685.2, 12300.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 4,014–4,789 | 4,674 | 4,674 | 4,674 | 100 | 0.41 | 3,662 | – | 9.1 | 96.4 | 69.2 | 168 | 0.57 | 5,434 | 7,794 |
| Wolverine (.NET, Redis) | 5 | 9,350–12,407 | 11,396 | 23,641 | 11,396 | 100 | 0.17 | 1,857 | – | 1.1 | 81.9 | 10.1 | 89.9 | 0.37 | 3,681 | 2,888 |
| BullMQ .NET (Redis) | 5 | 7,252–10,811 | 9,685 | – | 9,685 | 100 | 0.20 | 2,011 | – | 27.9 | 134 | 64.6 | 99.1 | 0.34 | 3,565 | 3,295 |
| BullMQ (Node, Redis) | 5 | 8,776–13,850 | 12,300 | – | 12,300 | 100 | 0.13 | 2,044 | – | 27.9 | 68.7 | 70.5 | 101 | 0.19 | 3,478 | 3,197 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 110
  bar [100, 98.6, 100, 100]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 99.9–100 | 100 | 26.6 | 51.3 | 100 | 22.1 | 91.7 | 7.4 | 151 | 3.0 | 7,474 | dispatch → stored finish |
| Wolverine (.NET, Redis) | 5 | 98.5–98.7 | 98.6 | 465 | 981 | 100 | 13.2 | 225 | 1.2 | 89.9 | 1.7 | 3,969 | send → handler return |
| BullMQ .NET (Redis) | 5 | 99.9–100 | 100 | 2.0 | 10.0 | 100 | 30.2 | 73.6 | 11.0 | 56.0 | 4.2 | 6,017 | add → completed event |
| BullMQ (Node, Redis) | 5 | 100–100 | 100 | 2.0 | 12.0 | 100 | 5.6 | 130 | 4.6 | 54.7 | 1.0 | 6,012 | add → completed event |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-redis", "wolverine-redis", "bullmq-dotnet-redis", "bullmq"]
  y-axis "jobs/s" 0 --> 550
  bar [499.5, 497.1, 499.7, 499.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 499–500 | 500 | 20.9 | 50.1 | 100 | 54.0 | 108 | 25.3 | 164 | 1.6 | 6,795 | dispatch → stored finish |
| Wolverine (.NET, Redis) | 5 | 494–499 | 497 | 487 | 988 | 100 | 31.1 | 235 | 4.2 | 70.6 | 0.80 | 3,881 | send → handler return |
| BullMQ .NET (Redis) | 5 | 499–500 | 500 | 3.0 | 19.0 | 100 | 79.9 | 81.8 | 31.3 | 73.4 | 2.3 | 4,826 | add → completed event |
| BullMQ (Node, Redis) | 5 | 496–500 | 500 | 2.0 | 35.0 | 100 | 15.9 | 139 | 18.7 | 74.2 | 0.71 | 5,531 | add → completed event |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | 1,379 → 1,970 (Wolverine) | 5,238 → 16,555 (Wolverine) | 5,413 → 20,727 (Wolverine) | 10,968 → 15,697 (BullMQ) | 11,429 → 14,236 (BullMQ) | 2,861 → 6,873 (BullMQ .NET) | 4,674 → 11,070 (BullMQ) |
| SQLite | – | – | – | – | – | – | – |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| Redis | 507 | 347 | 161 |

**Not applicable:** wolverine-redis bulk, wolverine-redis bulk-100 (no bulk-enqueue API).

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, wolverine-redis, bullmq-dotnet-redis, bullmq | v0.1.5-288-g426d5f14 | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| bullmq--normal | bullmq 6.7.2 | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 426d5f14 |
| bullmq-dotnet-redis--normal | bullmq-dotnet 1.3.7 (redis) | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 426d5f14 |
| runwick-redis--normal | runwick v0.1.5-288-g426d5f14 | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 426d5f14 |
| wolverine-redis--normal | wolverine 6.65.1 (redis) | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 426d5f14 |
| writefloor-redis--normal | writefloor-redis | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 426d5f14 |
