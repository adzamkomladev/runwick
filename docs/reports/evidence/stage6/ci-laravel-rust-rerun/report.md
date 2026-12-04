# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 3193
  bar [2902.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 2,618–3,273 | 2,903 | 0.31 | 0.51 | – | – | – | – | 12.4 | 16.7 | 0.12 | 1,671 | 5,523 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 17001
  bar [15455.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 12,837–15,823 | 15,456 | 1.0 | 2.4 | – | – | – | – | 30.8 | 32.1 | 0.04 | 1,505 | 2,193 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 30899
  bar [28089.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 27,933–29,326 | 28,090 | 2.2 | 3.3 | – | – | – | – | 46.1 | 41.0 | 0.04 | 1,485 | 1,724 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 91286
  bar [82987.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 79,681–86,207 | 82,988 | – | – | – | – | 34.3 | 62.4 | 0.01 | 1,221 | 1,398 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 79137
  bar [71942.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 67,797–77,821 | 71,942 | – | – | – | – | 28.2 | 59.8 | 0.01 | 1,221 | 1,502 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (jobs finished/s)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 1782
  bar [1619.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 1,578–1,650 | 1,620 | 1,620 | – | 100 | – | – | – | – | 20.4 | 21.6 | 99.1 | 0.26 | 3,365 | 10,237 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 1757
  bar [1597.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 1,589–1,660 | 1,598 | 1,597 | – | 100 | – | – | – | – | 20.0 | 21.5 | 88.8 | 0.27 | 3,364 | 10,332 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 110
  bar [100.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 100–100 | 100 | 1.0 | 2.0 | 100 | 5.9 | 60.4 | 4.3 | 64.2 | 1.1 | 4,739 |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 550
  bar [499.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 499–500 | 500 | 1.0 | 8.0 | 100 | 19.5 | 61.0 | 15.0 | 74.8 | 0.74 | 4,620 |

## cpu · drain-w16

Process a ready backlog with 16 worker slots (jobs finished/s)

```mermaid
xychart-beta
  title "cpu drain-w16: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 67
  bar [61.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 58.5–61.2 | 61.0 | 61.0 | – | 100 | – | – | – | – | 387 | 2.7 | 13.5 | 64.6 | 3,624 | 13,353 |

## cpu · steady-4

4 CPU-heavy jobs/s arriving for 60 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "cpu steady-4: jobs/s"
  x-axis ["laravel-rust"]
  y-axis "jobs/s" 0 --> 4
  bar [4.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Laravel for Rust (Redis) | 3 | 4.0–4.0 | 4.0 | 45.0 | 47.0 | 100 | 17.4 | 59.0 | 0.80 | 13.5 | 47.0 | 5,208 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| laravel-rust | v0.1.5-150-g677ee8ca | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |
| laravel-rust | v0.1.5-150-g677ee8ca | **NO** | bench-redis | redis@sha256:da23c2478319ceb4903857d77a2fd7aa5137d9e9d4c8165dafbacedac6403e95 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.11 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| laravel-rust--cpu | laravel-rust 0.2.0 (Rust, redis queue driver) | Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz | 4 | 15,982 | 677ee8ca |
| laravel-rust--normal | laravel-rust 0.2.0 (Rust, redis queue driver) | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | 677ee8ca |
