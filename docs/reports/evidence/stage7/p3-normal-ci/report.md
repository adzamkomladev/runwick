# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-sqlite"]
  y-axis "jobs/s" 0 --> 14034
  bar [12758.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (SQLite FULL) | 5 | 9,984–12,856 | 12,758 | 78.4 | – | – | 0.04 | – | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-sqlite"]
  y-axis "jobs/s" 0 --> 10151
  bar [9228.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (SQLite FULL) | 5 | 7,489–11,954 | 9,228 | 108 | – | – | 0.03 | – | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 4685
  bar [1917.4, 4258.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 1,612–1,978 | 1,917 | 0.42 | 2.3 | 0.64 | – | – | – | 118 | – | 0.78 | – | 86,610 |
| Wolverine (.NET, SQLite) | 5 | 4,034–4,516 | 4,259 | 0.20 | 1.6 | 0.39 | – | – | – | 135 | – | 0.67 | – | 4,747 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 3946
  bar [3587.5, 3187.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 3,186–3,609 | 3,588 | 4.1 | 7.7 | 0.48 | – | – | – | 164 | – | 0.51 | – | 55,011 |
| Wolverine (.NET, SQLite) | 5 | 3,054–3,253 | 3,188 | 3.3 | 29.2 | 0.25 | – | – | – | 84.2 | – | 0.31 | – | 46,998 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 3932
  bar [3574.2, 3205.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 3,198–3,744 | 3,574 | 17.4 | 26.9 | 0.48 | – | – | – | 166 | – | 0.51 | – | 54,548 |
| Wolverine (.NET, SQLite) | 5 | 3,000–3,354 | 3,206 | 18.6 | 60.3 | 0.32 | – | – | – | 101 | – | 0.37 | – | 47,800 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 7339
  bar [6671.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 6,272–6,692 | 6,672 | 0.19 | – | – | – | 126 | – | 0.21 | – | 14,601 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 7378
  bar [6707.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 6,595–6,717 | 6,707 | 0.19 | – | – | – | 124 | – | 0.20 | – | 14,814 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 3750
  bar [3408.9, 2055.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 2,454–3,605 | 3,409 | 3,411 | 3,409 | 100 | 0.53 | – | – | – | 169 | – | – | 0.76 | – | 54,182 |
| Wolverine (.NET, SQLite) | 5 | 2,053–2,380 | 2,055 | 2,348 | 2,055 | 100 | 0.43 | – | – | – | 85.1 | – | – | 0.65 | – | 59,743 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 3492
  bar [3174.6, 2071.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 2,858–3,940 | 3,175 | 3,176 | 3,175 | 100 | 0.54 | – | – | – | 164 | – | – | 0.76 | – | 42,567 |
| Wolverine (.NET, SQLite) | 5 | 2,033–2,281 | 2,072 | 2,282 | 2,072 | 100 | 0.43 | – | – | – | 86.0 | – | – | 0.66 | – | 59,413 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 110
  bar [99.9, 86.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick SQLite | 5 | 99.8–99.9 | 99.9 | 51.2 | 75.8 | 100 | 29.1 | 90.2 | – | – | 2.9 | – | dispatch → stored finish |
| Wolverine (.NET, SQLite) | 5 | 86.9–86.9 | 86.9 | 2,570 | 4,998 | 100 | 11.6 | 255 | – | – | 1.6 | – | send → handler return |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-sqlite", "wolverine-sqlite"]
  y-axis "jobs/s" 0 --> 549
  bar [499.2, 445.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick SQLite | 5 | 499–499 | 499 | 49.8 | 75.8 | 100 | 66.2 | 100 | – | – | 1.3 | – | dispatch → stored finish |
| Wolverine (.NET, SQLite) | 5 | 404–448 | 446 | 2,937 | 5,347 | 100 | 28.1 | 316 | – | – | 0.76 | – | send → handler return |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | – | – | – | – | – | – | – |
| SQLite | 1,917 → 3,833 (Wolverine) | 3,588 → 2,869 (Wolverine) | 3,574 → 2,885 (Wolverine) | 6,672 → – | 6,707 → – | 3,409 → 1,850 (Wolverine) | 3,175 → 1,864 (Wolverine) |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| SQLite | 261 | 78.4 | 182 |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--sqlite-wal-normal`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick SQLite | normal bulk | 6,672 | 6,627 | 1.007 | 0.968, 0.992, 0.993, 1.019, 1.007 | 0.968–1.019 |
| Runwick SQLite | normal bulk-100 | 6,707 | 6,595 | 1.017 | 1.032, 1.000, 1.003, 1.030, 0.978 | 0.978–1.032 |
| Runwick SQLite | normal drain-w16 | 3,409 | 3,206 | 1.063 | 1.124, 0.953, 1.019, 1.468, 0.735 | 0.735–1.468 |
| Runwick SQLite | normal drain-w64 | 3,175 | 3,743 | 0.848 | 1.053, 0.772, 0.730, 1.033, 0.837 | 0.730–1.053 |
| Runwick SQLite | normal enqueue-c1 | 1,917 | 1,516 | 1.264 | 1.063, 1.290, 1.258, 1.270, 1.267 | 1.063–1.290 |
| Runwick SQLite | normal enqueue-c16 | 3,588 | 3,326 | 1.079 | 0.942, 1.092, 1.015, 1.079, 1.086 | 0.942–1.092 |
| Runwick SQLite | normal enqueue-c64 | 3,574 | 3,362 | 1.063 | 0.959, 1.059, 1.090, 1.049, 1.100 | 0.959–1.100 |
| Runwick SQLite | normal steady-100 | 99.9 | 99.9 | 1.000 | 1.000, 1.000, 0.999, 1.000, 1.000 | 0.999–1.000 |
| Runwick SQLite | normal steady-500 | 499 | 499 | 1.000 | 1.000, 1.000, 1.000, 0.999, 1.000 | 0.999–1.000 |

**Not applicable:** wolverine-sqlite bulk, wolverine-sqlite bulk-100 (no bulk-enqueue API).

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-sqlite, runwick-sqlite, runwick-sqlite@base, wolverine-sqlite | v0.1.5-292-g33e87793 | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-sqlite--normal | runwick v0.1.5-292-g33e87793 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 33e87793 |
| runwick-sqlite@base--normal | runwick v0.1.5-292-g33e87793 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 33e87793 |
| wolverine-sqlite--normal | wolverine 6.65.1 (sqlite) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 33e87793 |
| writefloor-sqlite--normal | writefloor-sqlite | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 33e87793 |
