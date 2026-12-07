# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 2174
  bar [1976]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 1,600–2,384 | 1,976 | 506 | – | – | 0.51 | – | 0.99 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 17440
  bar [15854.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 2,814–20,633 | 15,855 | 63.1 | – | – | 0.08 | – | 0.97 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 1130
  bar [1027.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 614–1,146 | 1,027 | 0.78 | 2.8 | 1.0 | 2,853 | – | 22.0 | 83.1 | 24.0 | 1.3 | 3,209 | 8,104 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 4020
  bar [3654.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,308–4,396 | 3,654 | 3.4 | 23.2 | 0.56 | 2,570 | – | 22.0 | 132 | 59.2 | 0.62 | 2,574 | 4,252 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 4279
  bar [3889.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,187–4,403 | 3,890 | 13.7 | 75.8 | 0.56 | 2,563 | – | 22.0 | 130 | 66.1 | 0.64 | 2,568 | 5,124 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 8404
  bar [7640.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 5,186–7,834 | 7,640 | 0.17 | 1,889 | – | 3.2 | 76.6 | 47.9 | 0.21 | 1,892 | 3,490 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 8286
  bar [7532.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 7,040–7,888 | 7,532 | 0.18 | 1,889 | – | 3.2 | 78.0 | 48.9 | 0.22 | 1,892 | 3,480 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 2537
  bar [2306.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,057–2,531 | 2,306 | 2,308 | 2,306 | 100 | 0.72 | 3,901 | – | 14.1 | 95.2 | 59.5 | 169 | 0.95 | 5,995 | 9,464 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 4186
  bar [3805.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,246–3,889 | 3,806 | 3,807 | 3,806 | 100 | 0.52 | 3,668 | – | 9.3 | 99.0 | 65.9 | 167 | 0.74 | 5,761 | 7,757 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 110
  bar [100]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 99.9–100 | 100 | 27.6 | 102 | 100 | 26.2 | 101 | 8.3 | 154 | 3.5 | 7,858 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 549
  bar [499.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 470–500 | 499 | 22.1 | 106 | 100 | 63.2 | 103 | 30.5 | 164 | 1.9 | 7,175 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | 1,027 → – | 3,654 → – | 3,890 → – | 7,640 → – | 7,532 → – | 2,306 → – | 3,806 → – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--redis-functions`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick Redis | normal bulk | 7,640 | 7,797 | 0.980 | 0.902, 1.025, 0.665, 1.225, 0.962 | 0.665–1.225 |
| Runwick Redis | normal bulk-100 | 7,532 | 7,740 | 0.973 | 0.915, 0.960, 0.910, 1.269, 1.024 | 0.910–1.269 |
| Runwick Redis | normal drain-w16 | 2,306 | 2,310 | 0.999 | 0.999, 0.873, 0.925, 1.118, 1.038 | 0.873–1.118 |
| Runwick Redis | normal drain-w64 | 3,806 | 3,662 | 1.039 | 1.001, 1.062, 0.936, 1.185, 1.023 | 0.936–1.185 |
| Runwick Redis | normal enqueue-c1 | 1,027 | 1,055 | 0.973 | 0.767, 0.929, 0.575, 1.241, 2.081 | 0.575–2.081 |
| Runwick Redis | normal enqueue-c16 | 3,654 | 3,879 | 0.942 | 0.970, 1.091, 0.554, 1.136, 1.082 | 0.554–1.136 |
| Runwick Redis | normal enqueue-c64 | 3,890 | 4,055 | 0.959 | 0.959, 0.823, 0.547, 1.186, 1.046 | 0.547–1.186 |
| Runwick Redis | normal steady-100 | 100 | 99.9 | 1.001 | 1.000, 1.001, 1.000, 1.001, 1.000 | 1.000–1.001 |
| Runwick Redis | normal steady-500 | 499 | 499 | 1.000 | 0.999, 0.942, 1.028, 1.028, 1.000 | 0.942–1.028 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-261-g94b00b92 | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-redis--normal | runwick v0.1.5-261-g94b00b92 | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 94b00b92 |
| runwick-redis@base--normal | runwick v0.1.5-261-g94b00b92 | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 94b00b92 |
| writefloor-redis--normal | writefloor-redis | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | 94b00b92 |
