# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 2115
  bar [1922.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 1,800–2,012 | 1,922 | 520 | – | – | 0.46 | – | 1.00 |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-redis"]
  y-axis "jobs/s" 0 --> 18110
  bar [16463.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one XADD (Redis AOF always) | 5 | 12,460–17,667 | 16,463 | 60.7 | – | – | 0.09 | – | 0.99 |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 979
  bar [890.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 787–908 | 890 | 1.0 | 1.6 | 1.4 | 2,576 | – | 21.0 | 91.3 | 28.8 | 1.7 | 2,645 | 7,899 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 3508
  bar [3188.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,016–3,227 | 3,189 | 4.6 | 7.6 | 0.64 | 2,224 | – | 21.0 | 119 | 69.1 | 0.72 | 2,228 | 4,232 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 3623
  bar [3293.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 3,189–3,396 | 3,294 | 18.1 | 35.2 | 0.64 | 2,216 | – | 21.0 | 118 | 75.2 | 0.72 | 2,220 | 5,068 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 7448
  bar [6771.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 6,641–7,187 | 6,771 | 0.22 | 1,565 | – | 3.2 | 85.0 | 54.8 | 0.26 | 1,568 | 3,478 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 7578
  bar [6889.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 6,812–7,144 | 6,889 | 0.22 | 1,565 | – | 3.2 | 87.1 | 56.2 | 0.27 | 1,568 | 3,457 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 1974
  bar [1794.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 1,780–1,814 | 1,795 | 1,795 | 1,795 | 100 | 0.90 | 3,910 | – | 13.4 | 86.4 | 69.8 | 167 | 1.2 | 5,679 | 9,360 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 3016
  bar [2741.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,688–2,812 | 2,742 | 2,743 | 2,742 | 100 | 0.68 | 3,662 | – | 9.0 | 92.2 | 72.9 | 167 | 0.95 | 5,432 | 7,708 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 110
  bar [99.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 99.9–100 | 99.9 | 27.8 | 52.5 | 100 | 30.3 | 91.9 | 11.9 | 152 | 4.3 | 7,505 | dispatch → stored finish |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 550
  bar [499.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick Redis | 5 | 500–500 | 500 | 6.6 | 55.3 | 100 | 82.8 | 102 | 55.0 | 163 | 2.8 | 7,657 | dispatch → stored finish |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | 890 → – | 3,189 → – | 3,294 → – | 6,771 → – | 6,889 → – | 1,795 → – | 2,742 → – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick Redis | normal bulk | 6,771 | 6,496 | 1.042 | 1.039, 1.029, 1.074, 1.077, 1.093 | 1.029–1.093 |
| Runwick Redis | normal bulk-100 | 6,889 | 6,476 | 1.064 | 1.085, 1.048, 1.071, 1.064, 1.092 | 1.048–1.092 |
| Runwick Redis | normal drain-w16 | 1,795 | 1,798 | 0.998 | 0.983, 0.986, 1.005, 1.001, 1.013 | 0.983–1.013 |
| Runwick Redis | normal drain-w64 | 2,742 | 2,739 | 1.001 | 0.993, 0.985, 1.007, 1.011, 1.026 | 0.985–1.026 |
| Runwick Redis | normal enqueue-c1 | 890 | 846 | 1.053 | 0.956, 1.055, 1.081, 1.027, 1.053 | 0.956–1.081 |
| Runwick Redis | normal enqueue-c16 | 3,189 | 3,136 | 1.017 | 0.962, 1.032, 1.051, 1.025, 1.009 | 0.962–1.051 |
| Runwick Redis | normal enqueue-c64 | 3,294 | 3,273 | 1.006 | 0.974, 1.001, 1.068, 1.029, 1.040 | 0.974–1.068 |
| Runwick Redis | normal steady-100 | 99.9 | 100 | 0.999 | 1.000, 1.000, 0.999, 1.000, 1.000 | 0.999–1.000 |
| Runwick Redis | normal steady-500 | 500 | 500 | 1.000 | 1.000, 1.000, 1.000, 0.999, 0.999 | 0.999–1.000 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-283-g45aea1c5 | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-redis--normal | runwick v0.1.5-283-g45aea1c5 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 45aea1c5 |
| runwick-redis@base--normal | runwick v0.1.5-282-ga68cef45 | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | a68cef45 |
| writefloor-redis--normal | writefloor-redis | INTEL(R) XEON(R) PLATINUM 8573C | 4 | 15,982 | 45aea1c5 |
