# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-sqlite"]
  y-axis "jobs/s" 0 --> 13069
  bar [11880.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (SQLite FULL) | 5 | 10,373–12,919 | 11,881 | 84.2 | – | – | 0.04 | – | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-sqlite"]
  y-axis "jobs/s" 0 --> 10148
  bar [9225.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (SQLite FULL) | 5 | 7,479–11,938 | 9,226 | 108 | – | – | 0.03 | – | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 4969
  bar [1465.9, 4517.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 1,384–1,565 | 1,466 | 0.61 | 1.4 | 0.74 | – | – | – | 106 | – | 0.88 | – | 116,423 |
| Wolverine (.NET, SQLite) | 5 | 3,987–4,607 | 4,517 | 0.18 | 1.8 | 0.37 | – | – | – | 135 | – | 0.65 | – | 5,495 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 3681
  bar [3346.7, 3005.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 2,953–3,474 | 3,347 | 4.6 | 8.0 | 0.47 | – | – | – | 153 | – | 0.51 | – | 51,894 |
| Wolverine (.NET, SQLite) | 5 | 2,828–3,245 | 3,006 | 3.5 | 32.4 | 0.26 | – | – | – | 80.9 | – | 0.32 | – | 47,456 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 3759
  bar [3417, 3235.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 3,042–3,479 | 3,417 | 18.7 | 31.1 | 0.48 | – | – | – | 154 | – | 0.51 | – | 52,959 |
| Wolverine (.NET, SQLite) | 5 | 3,114–3,541 | 3,235 | 17.3 | 73.0 | 0.30 | – | – | – | 104 | – | 0.36 | – | 47,386 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 7100
  bar [6454.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 6,080–6,695 | 6,454 | 0.20 | – | – | – | 124 | – | 0.21 | – | 14,407 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 7288
  bar [6625.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 6,301–6,812 | 6,626 | 0.19 | – | – | – | 123 | – | 0.20 | – | 14,530 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 3407
  bar [3096.9, 2080.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 2,573–3,394 | 3,097 | 3,098 | 3,097 | 100 | 0.57 | – | – | – | 166 | – | – | 0.78 | – | 55,472 |
| Wolverine (.NET, SQLite) | 5 | 2,048–2,147 | 2,080 | 2,326 | 2,080 | 100 | 0.43 | – | – | – | 85.4 | – | – | 0.65 | – | 58,540 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 4095
  bar [3723.0, 2062.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 2,934–3,975 | 3,723 | 3,726 | 3,723 | 100 | 0.47 | – | – | – | 167 | – | – | 0.69 | – | 43,140 |
| Wolverine (.NET, SQLite) | 5 | 2,044–2,220 | 2,062 | 2,277 | 2,062 | 100 | 0.43 | – | – | – | 84.9 | – | – | 0.65 | – | 60,325 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 110
  bar [99.8, 86.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick SQLite | 5 | 99.8–99.9 | 99.8 | 51.7 | 75.6 | 100 | 29.6 | 91.5 | – | – | 3.0 | – | dispatch → stored finish |
| Wolverine (.NET, SQLite) | 5 | 86.9–87.0 | 86.9 | 2,559 | 4,997 | 100 | 11.3 | 261 | – | – | 1.5 | – | send → handler return |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 549
  bar [499.5, 448]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick SQLite | 5 | 499–500 | 500 | 49.1 | 75.2 | 100 | 68.8 | 106 | – | – | 1.4 | – | dispatch → stored finish |
| Wolverine (.NET, SQLite) | 5 | 448–451 | 448 | 2,916 | 5,322 | 100 | 27.8 | 320 | – | – | 0.75 | – | send → handler return |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | – | – | – | – | – | – | – |
| SQLite | 1,466 → 4,065 (Wolverine) | 3,347 → 2,705 (Wolverine) | 3,417 → 2,912 (Wolverine) | 6,454 → – | 6,626 → – | 3,097 → 1,872 (Wolverine) | 3,723 → 1,856 (Wolverine) |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| SQLite | 246 | 84.2 | 162 |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick SQLite | normal bulk | 6,454 | 6,576 | 0.981 | 0.920, 0.996, 0.968, 0.982, 1.018 | 0.920–1.018 |
| Runwick SQLite | normal bulk-100 | 6,626 | 6,576 | 1.007 | 1.003, 0.983, 0.964, 1.011, 1.037 | 0.964–1.037 |
| Runwick SQLite | normal drain-w16 | 3,097 | 3,147 | 0.984 | 1.423, 1.317, 0.838, 0.797, 0.973 | 0.797–1.423 |
| Runwick SQLite | normal drain-w64 | 3,723 | 3,849 | 0.967 | 0.762, 0.928, 1.003, 1.073, 1.347 | 0.762–1.347 |
| Runwick SQLite | normal enqueue-c1 | 1,466 | 1,503 | 0.976 | 0.918, 0.978, 0.972, 1.018, 1.009 | 0.918–1.018 |
| Runwick SQLite | normal enqueue-c16 | 3,347 | 3,372 | 0.993 | 0.848, 0.993, 0.995, 1.024, 1.024 | 0.848–1.024 |
| Runwick SQLite | normal enqueue-c64 | 3,417 | 3,343 | 1.022 | 0.915, 1.012, 0.951, 1.040, 1.060 | 0.915–1.060 |
| Runwick SQLite | normal steady-100 | 99.8 | 99.9 | 0.999 | 0.999, 1.000, 0.999, 1.000, 1.000 | 0.999–1.000 |
| Runwick SQLite | normal steady-500 | 500 | 499 | 1.000 | 1.000, 1.000, 0.999, 1.000, 1.001 | 0.999–1.001 |

**Not applicable:** wolverine-sqlite bulk, wolverine-sqlite bulk-100 (no bulk-enqueue API).

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-sqlite, runwick-sqlite, runwick-sqlite@base, wolverine-sqlite | v0.1.5-295-g554383b1 | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-sqlite--normal | runwick v0.1.5-295-g554383b1 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 554383b1 |
| runwick-sqlite@base--normal | runwick v0.1.5-294-g70a70e6f | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 70a70e6f |
| wolverine-sqlite--normal | wolverine 6.65.1 (sqlite) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 554383b1 |
| writefloor-sqlite--normal | writefloor-sqlite | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 554383b1 |
