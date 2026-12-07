# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 5145
  bar [4677.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 4,609–4,999 | 4,678 | 214 | – | – | 0.30 | – | 0.99 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 42671
  bar [38791.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 33,472–39,444 | 38,792 | 25.8 | – | – | 0.05 | – | 0.99 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 1427
  bar [1297.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 1,105–1,345 | 1,297 | 0.73 | 1.1 | 0.89 | 2,893 | – | 21.0 | 88.3 | 29.7 | 1.1 | 2,962 | 15,847 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 5286
  bar [4805.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,831–4,892 | 4,806 | 3.1 | 5.1 | 0.49 | 2,553 | – | 21.0 | 138 | 73.5 | 0.54 | 2,557 | 8,469 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 5306
  bar [4823.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 4,617–4,936 | 4,823 | 12.5 | 20.1 | 0.49 | 2,529 | – | 21.0 | 133 | 79.5 | 0.55 | 2,533 | 10,249 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 8698
  bar [7907]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 7,831–8,164 | 7,907 | 0.17 | 1,888 | – | 3.2 | 75.6 | 55.3 | 0.20 | 1,890 | 6,934 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 8684
  bar [7894.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 7,793–8,051 | 7,895 | 0.17 | 1,888 | – | 3.2 | 73.1 | 55.3 | 0.20 | 1,890 | 6,963 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 2968
  bar [2698.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,656–2,819 | 2,698 | 2,699 | 2,698 | 100 | 0.72 | 3,915 | – | 13.4 | 97.8 | 72.8 | 164 | 0.93 | 6,006 | 18,846 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 4383
  bar [3984.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,959–4,040 | 3,985 | 3,986 | 3,985 | 100 | 0.49 | 3,662 | – | 9.0 | 90.8 | 75.1 | 169 | 0.69 | 5,753 | 15,579 |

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
| Runwick Redis | 5 | 99.9–100 | 100 | 26.3 | 51.3 | 100 | 21.8 | 91.0 | 8.2 | 150 | 3.1 | 7,801 | dispatch → stored finish |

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
| Runwick Redis | 5 | 499–500 | 499 | 20.5 | 47.2 | 100 | 50.8 | 99.1 | 30.9 | 159 | 1.7 | 7,129 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | 1,297 → – | 4,806 → – | 4,823 → – | 7,907 → – | 7,895 → – | 2,698 → – | 3,985 → – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick Redis | normal bulk | 7,907 | 7,910 | 1.000 | 0.991, 1.004, 1.032, 1.000, 0.985 | 0.985–1.032 |
| Runwick Redis | normal bulk-100 | 7,895 | 7,907 | 0.998 | 0.992, 0.967, 1.022, 0.968, 1.005 | 0.967–1.022 |
| Runwick Redis | normal drain-w16 | 2,698 | 2,700 | 0.999 | 0.984, 0.999, 1.048, 0.988, 0.967 | 0.967–1.048 |
| Runwick Redis | normal drain-w64 | 3,985 | 3,931 | 1.014 | 1.014, 0.984, 1.028, 0.992, 1.008 | 0.984–1.028 |
| Runwick Redis | normal enqueue-c1 | 1,297 | 1,293 | 1.004 | 0.855, 0.993, 1.052, 1.021, 1.006 | 0.855–1.052 |
| Runwick Redis | normal enqueue-c16 | 4,806 | 4,660 | 1.031 | 0.822, 1.045, 1.049, 1.024, 1.044 | 0.822–1.049 |
| Runwick Redis | normal enqueue-c64 | 4,823 | 4,682 | 1.030 | 0.986, 1.006, 1.075, 1.004, 1.048 | 0.986–1.075 |
| Runwick Redis | normal steady-100 | 100 | 99.9 | 1.001 | 1.001, 1.001, 1.001, 1.000, 1.000 | 1.000–1.001 |
| Runwick Redis | normal steady-500 | 499 | 500 | 1.000 | 1.000, 1.000, 1.000, 1.000, 1.000 | 1.000–1.000 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-257-gd771dcce | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-redis--normal | runwick v0.1.5-257-gd771dcce | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | d771dcce |
| runwick-redis@base--normal | runwick v0.1.5-256-g999771fa | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 999771fa |
| writefloor-redis--normal | writefloor-redis | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | d771dcce |
