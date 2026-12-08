# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · floor-c1

The cheapest durable 1 KiB write the store accepts, one caller, no queue code (mean µs per write is the budget)

```mermaid
xychart-beta
  title "normal floor-c1: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 4625
  bar [4204.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 3,512–4,300 | 4,204 | 238 | – | – | 0.40 | 1,198 | – |

## normal · floor-c16

The same write from 16 concurrent callers

```mermaid
xychart-beta
  title "normal floor-c16: jobs/s"
  x-axis ["writefloor-pg"]
  y-axis "jobs/s" 0 --> 15973
  bar [14521]
```

| Library | Rounds | Jobs/s range | Jobs/s | Mean µs/write | p50 ms | p99 ms | Timed CPU ms/job | Timed WAL B/job | Timed Redis cmds/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Floor: one INSERT (PG) | 5 | 14,005–15,555 | 14,521 | 68.9 | – | – | 0.19 | 1,212 | – |

## normal · enqueue-c1

Push one job at a time, 1 caller (jobs added/s, add latency)

```mermaid
xychart-beta
  title "normal enqueue-c1: jobs/s"
  x-axis ["runwick-pg", "wolverine-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 2482
  bar [787.7, 939.5, 2256.7, 1346.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 737–795 | 788 | 1.1 | 2.4 | 1.8 | 4,091 | 4,080 | – | 75.9 | 54.7 | 2.1 | 4,298 | 47,895 |
| Wolverine (.NET, PG) | 5 | 890–966 | 940 | 1.0 | 1.6 | 1.9 | 3,305 | 3,301 | – | 121 | 39.7 | 2.4 | 3,455 | 61,059 |
| River (Go, PG) | 5 | 2,014–2,275 | 2,257 | 0.44 | 0.62 | 0.21 | 3,297 | 1,831 | – | 39.4 | 54.3 | 0.45 | 3,319 | 24,990 |
| pg-boss (Node, PG) | 5 | 1,305–1,386 | 1,347 | 0.75 | 1.1 | 0.69 | 4,606 | 1,688 | – | 27.1 | 71.2 | 0.83 | 4,649 | 25,047 |

## normal · enqueue-c16

Push one job at a time, 16 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c16: jobs/s"
  x-axis ["runwick-pg", "wolverine-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9615
  bar [2252.4, 4230.4, 8741.1, 4614.1]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,115–2,260 | 2,252 | 6.4 | 16.1 | 1.6 | 4,072 | 4,191 | – | 111 | 208 | 1.6 | 4,113 | 22,433 |
| Wolverine (.NET, PG) | 5 | 4,080–4,335 | 4,230 | 3.5 | 7.4 | 0.68 | 2,550 | 3,274 | – | 138 | 107 | 0.78 | 2,581 | 21,329 |
| River (Go, PG) | 5 | 8,416–8,906 | 8,741 | 1.7 | 3.7 | 0.34 | 3,310 | 1,838 | – | 86.2 | 202 | 0.35 | 3,315 | 18,509 |
| pg-boss (Node, PG) | 5 | 4,502–4,687 | 4,614 | 3.3 | 7.4 | 0.74 | 4,616 | 1,791 | – | 46.6 | 276 | 0.76 | 4,625 | 16,656 |

## normal · enqueue-c64

Push one job at a time, 64 concurrent callers

```mermaid
xychart-beta
  title "normal enqueue-c64: jobs/s"
  x-axis ["runwick-pg", "wolverine-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9987
  bar [1972.3, 6297, 9079.3, 4770.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,773–2,083 | 1,972 | 25.9 | 123 | 1.9 | 4,086 | 4,675 | – | 104 | 238 | 1.9 | 4,130 | 14,472 |
| Wolverine (.NET, PG) | 5 | 5,620–6,410 | 6,297 | 9.1 | 18.3 | 0.49 | 2,328 | 3,268 | – | 124 | 121 | 0.61 | 2,360 | 11,526 |
| River (Go, PG) | 5 | 8,711–9,238 | 9,079 | 6.7 | 10.8 | 0.34 | 3,312 | 1,840 | – | 89.7 | 210 | 0.35 | 3,317 | 10,653 |
| pg-boss (Node, PG) | 5 | 4,141–4,818 | 4,770 | 11.5 | 43.4 | 0.75 | 4,626 | 1,925 | – | 48.2 | 293 | 0.78 | 4,636 | 7,266 |

## normal · bulk

Push 20,000 jobs with the library's bulk API

```mermaid
xychart-beta
  title "normal bulk: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 57359
  bar [7955.7, 52144.1, 47378.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 7,575–8,136 | 7,956 | 0.17 | 1,644 | 3,402 | – | 82.6 | 45.4 | 0.20 | 1,665 | 9,486 |
| River (Go, PG) | 5 | 48,843–55,764 | 52,144 | 0.03 | 2,316 | 1,793 | – | 52.1 | 76.6 | 0.03 | 2,317 | 5,784 |
| pg-boss (Node, PG) | 5 | 40,055–47,574 | 47,379 | 0.02 | 1,057 | 1,601 | – | 33.5 | 78.7 | 0.04 | 1,061 | 5,549 |

## normal · bulk-100

Push 20,000 jobs, 100 per call for every library that takes a chunk size

```mermaid
xychart-beta
  title "normal bulk-100: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 47288
  bar [7621.5, 42989.5, 35631.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 7,507–7,932 | 7,622 | 0.18 | 1,668 | 3,412 | – | 76.4 | 51.5 | 0.21 | 1,689 | 9,333 |
| River (Go, PG) | 5 | 41,028–45,033 | 42,990 | 0.03 | 2,316 | 1,784 | – | 68.4 | 67.5 | 0.04 | 2,324 | 4,255 |
| pg-boss (Node, PG) | 5 | 33,639–39,176 | 35,632 | 0.03 | 1,080 | 1,591 | – | 30.2 | 72.9 | 0.04 | 1,088 | 3,897 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "wolverine-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 9327
  bar [1889.3, 77.7, 8479.0, 6299.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,833–2,047 | 1,889 | 1,890 | 1,889 | 100 | 1.1 | 3,966 | 7,681 | – | 90.5 | 127 | 696 | 1.4 | 5,656 | 42,064 |
| Wolverine (.NET, PG) | 5 | 77.4–78.4 | 77.7 | 78.1 | 77.7 | 100 | 1.1 | 1,860 | 3,656 | – | 7.0 | 6.3 | 454 | 1.7 | 4,425 | 47,054 |
| River (Go, PG) | 5 | 7,837–8,669 | 8,479 | – | 8,479 | 100 | 0.12 | 2,634 | 3,993 | – | 44.7 | 56.9 | 355 | 0.14 | 3,776 | 19,769 |
| pg-boss (Node, PG) | 5 | 5,452–6,302 | 6,299 | – | 6,299 | 100 | 0.17 | 1,762 | 3,029 | – | 28.5 | 76.5 | 339 | 0.20 | 2,821 | 16,862 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "wolverine-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 20769
  bar [3052.0, 77.7, 18881.3, 9859.5]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,926–3,198 | 3,052 | 3,052 | 3,052 | 100 | 0.85 | 3,689 | 7,992 | – | 108 | 150 | 724 | 1.1 | 5,377 | 25,879 |
| Wolverine (.NET, PG) | 5 | 77.5–77.8 | 77.7 | 78.0 | 77.7 | 100 | 0.97 | 1,831 | 3,641 | – | 6.8 | 5.8 | 461 | 1.6 | 4,397 | 36,335 |
| River (Go, PG) | 5 | 33.3–18,959 | 18,881 | – | 18,881 | 100 | 0.10 | 2,619 | 4,006 | – | 71.2 | 97.8 | 357 | 0.12 | 3,760 | 12,490 |
| pg-boss (Node, PG) | 5 | 8,278–9,892 | 9,860 | – | 9,860 | 100 | 0.11 | 1,582 | 3,135 | – | 31.0 | 78.7 | 364 | 0.15 | 2,641 | 10,512 |

## normal · steady-100

100 jobs/s arriving for 30 s: finished/s and enqueue-to-finished latency

```mermaid
xychart-beta
  title "normal steady-100: jobs/s"
  x-axis ["runwick-pg", "wolverine-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 110
  bar [99.8, 71.7, 99.8, 99.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 99.8–99.9 | 99.8 | 53.9 | 80.0 | 100 | 27.8 | 125 | 28.9 | 589 | 5.8 | 11,213 | dispatch → stored finish |
| Wolverine (.NET, PG) | 5 | 71.4–71.8 | 71.7 | 7,962 | 11,808 | 100 | 14.8 | 261 | 5.1 | 391 | 3.2 | 5,356 | send → handler return |
| River (Go, PG) | 5 | 99.8–99.9 | 99.8 | 125 | 245 | 100 | 7.2 | 17.3 | 6.2 | 353 | 1.3 | 6,797 | insert → completion event |
| pg-boss (Node, PG) | 5 | 99.8–100.0 | 99.8 | 253 | 502 | 100 | 3.8 | 85.9 | 6.9 | 344 | 1.1 | 6,257 | created → handler return |

## normal · steady-500

500 jobs/s arriving for 30 s

```mermaid
xychart-beta
  title "normal steady-500: jobs/s"
  x-axis ["runwick-pg", "river", "pgboss"]
  y-axis "jobs/s" 0 --> 549
  bar [499.5, 499.3, 491.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | p50 ms | p99 ms | Done % | App CPU % | App mem MB | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Latency spans |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| Runwick PostgreSQL | 5 | 499–500 | 500 | 30.0 | 233 | 100 | 68.0 | 136 | 125 | 764 | 4.0 | 9,808 | dispatch → stored finish |
| River (Go, PG) | 5 | 499–499 | 499 | 88.7 | 240 | 100 | 26.2 | 17.5 | 26.5 | 353 | 1.1 | 6,742 | insert → completion event |
| pg-boss (Node, PG) | 5 | 492–499 | 492 | 259 | 504 | 100 | 9.1 | 141 | 30.1 | 347 | 0.80 | 6,167 | created → handler return |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 788 → 2,031 (River) | 2,252 → 7,867 (River) | 1,972 → 8,171 (River) | 7,956 → 46,930 (River) | 7,622 → 38,691 (River) | 1,889 → 7,631 (River) | 3,052 → 16,993 (River) |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | – | – |

## Cost budgets

Microseconds one synchronous caller has per accepted job at the single-caller target, against the mean cost of the bare store write (floor-c1) on this disk. If the floor already uses the budget, the target is out of reach on this hardware.

| Store | Budget µs/job | Bare write µs | Left for Runwick µs |
|---|---:|---:|---:|
| PostgreSQL | 492 | 238 | 254 |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal bulk | 7,956 | 8,201 | 0.970 | 0.972, 0.970, 1.024, 0.943, 1.050 | 0.943–1.050 |
| Runwick PostgreSQL | normal bulk-100 | 7,622 | 7,689 | 0.991 | 0.961, 0.986, 1.035, 1.032, 0.997 | 0.961–1.035 |
| Runwick PostgreSQL | normal drain-w16 | 1,889 | 2,064 | 0.915 | 0.944, 0.904, 0.992, 0.972, 0.950 | 0.904–0.992 |
| Runwick PostgreSQL | normal drain-w64 | 3,052 | 3,149 | 0.969 | 0.973, 0.956, 0.968, 1.034, 0.953 | 0.953–1.034 |
| Runwick PostgreSQL | normal enqueue-c1 | 788 | 858 | 0.918 | 0.919, 0.894, 0.908, 0.885, 0.910 | 0.885–0.919 |
| Runwick PostgreSQL | normal enqueue-c16 | 2,252 | 2,421 | 0.930 | 1.034, 0.844, 0.941, 0.909, 0.930 | 0.844–1.034 |
| Runwick PostgreSQL | normal enqueue-c64 | 1,972 | 2,108 | 0.936 | 0.937, 0.806, 0.969, 0.919, 0.977 | 0.806–0.977 |
| Runwick PostgreSQL | normal steady-100 | 99.8 | 99.8 | 1.000 | 1.001, 1.000, 1.000, 1.001, 0.999 | 0.999–1.001 |
| Runwick PostgreSQL | normal steady-500 | 500 | 500 | 1.000 | 1.000, 0.999, 1.001, 0.999, 1.001 | 0.999–1.001 |

## Incomplete rounds

Reported, never counted in a median: the store did not agree with the harness that every accepted job finished.

| Library | Test | Round | What the store holds | How far it got |
|---|---|---:|---|---|
| Wolverine (.NET, PG) | normal steady-500 | 1 | succeeded 6780 failed 0 unfinished 8212 of 14992 | – |
| Wolverine (.NET, PG) | normal steady-500 | 2 | succeeded 6780 failed 0 unfinished 8210 of 14990 | – |
| Wolverine (.NET, PG) | normal steady-500 | 3 | succeeded 6740 failed 0 unfinished 8252 of 14992 | – |
| Wolverine (.NET, PG) | normal steady-500 | 4 | succeeded 6760 failed 0 unfinished 8232 of 14992 | – |
| Wolverine (.NET, PG) | normal steady-500 | 5 | succeeded 6760 failed 0 unfinished 8230 of 14990 | – |

**Not applicable:** wolverine-pg bulk, wolverine-pg bulk-100 (no bulk-enqueue API).

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base, river, pgboss, wolverine-pg | v0.1.5-327-g4d677fdf | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| pgboss--normal | pg-boss 12.38.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 4d677fdf |
| river--normal | river v0.50.0 | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 4d677fdf |
| runwick-pg--normal | runwick v0.1.5-327-g4d677fdf | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 4d677fdf |
| runwick-pg@base--normal | runwick v0.1.5-326-g4c6cf99e | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 4c6cf99e |
| wolverine-pg--normal | wolverine 6.65.1 (postgres) | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 4d677fdf |
| writefloor-pg--normal | writefloor-postgres | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | 4d677fdf |
