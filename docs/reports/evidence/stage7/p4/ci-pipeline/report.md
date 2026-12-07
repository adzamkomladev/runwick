# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · drain-w1

Process a ready backlog with one worker slot

```mermaid
xychart-beta
  title "normal drain-w1: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 787
  bar [300.9, 715.9, 591.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 298–303 | 301 | 301 | 301 | 100 | 6.2 | 5,194 | 9,202 | – | 95.3 | 90.4 | 344 | 7.0 | 6,972 | 36,306 |
| Runwick SQLite | 5 | 619–742 | 716 | 716 | 716 | 100 | 2.3 | – | – | – | 156 | – | – | 2.6 | – | 158,599 |
| Runwick Redis | 5 | 569–597 | 591 | 591 | 591 | 100 | 2.8 | 5,119 | – | 37.1 | 119 | 38.6 | 74.9 | 3.1 | 7,057 | 31,574 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 3010
  bar [1669.3, 2170.6, 2736.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,624–1,674 | 1,669 | 1,670 | 1,669 | 100 | 1.9 | 3,743 | 7,696 | – | 117 | 184 | 717 | 2.3 | 5,417 | 22,829 |
| Runwick SQLite | 5 | 2,017–3,336 | 2,171 | 2,171 | 2,171 | 100 | 0.74 | – | – | – | 153 | – | – | 0.96 | – | 56,341 |
| Runwick Redis | 5 | 2,685–2,821 | 2,736 | 2,737 | 2,736 | 100 | 0.72 | 3,890 | – | 13.8 | 102 | 73.6 | 170 | 0.92 | 5,658 | 18,357 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 4510
  bar [2313.5, 3499.0, 4100.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,288–2,341 | 2,314 | 2,313 | 2,314 | 100 | 1.5 | 3,598 | 8,116 | – | 125 | 208 | 726 | 2.0 | 5,273 | 13,331 |
| Runwick SQLite | 5 | 2,115–4,190 | 3,499 | 3,501 | 3,499 | 100 | 0.51 | – | – | – | 155 | – | – | 0.72 | – | 43,549 |
| Runwick Redis | 5 | 4,029–4,128 | 4,100 | 4,102 | 4,100 | 100 | 0.49 | 3,663 | – | 9.1 | 92.5 | 76.9 | 169 | 0.68 | 5,431 | 15,369 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | 1,669 → – | 2,314 → – |
| Redis | – | – | – | – | – | 2,736 → – | 4,100 → – |
| SQLite | – | – | – | – | – | 2,171 → – | 3,499 → – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--claims-in-flight 2`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal drain-w1 | 301 | 300 | 1.001 | 0.987, 1.005, 1.000, 0.997, 0.999 | 0.987–1.005 |
| Runwick Redis | normal drain-w1 | 591 | 596 | 0.992 | 1.006, 0.967, 1.002, 0.980, 0.982 | 0.967–1.006 |
| Runwick SQLite | normal drain-w1 | 716 | 735 | 0.974 | 0.782, 1.110, 1.020, 1.007, 0.937 | 0.782–1.110 |
| Runwick PostgreSQL | normal drain-w16 | 1,669 | 1,350 | 1.237 | 1.227, 1.238, 1.241, 1.250, 1.196 | 1.196–1.250 |
| Runwick Redis | normal drain-w16 | 2,736 | 2,713 | 1.008 | 0.990, 1.014, 1.012, 0.992, 1.081 | 0.990–1.081 |
| Runwick SQLite | normal drain-w16 | 2,171 | 2,626 | 0.827 | 1.006, 0.914, 0.671, 0.633, 1.288 | 0.633–1.288 |
| Runwick PostgreSQL | normal drain-w64 | 2,314 | 1,961 | 1.180 | 1.167, 1.186, 1.143, 1.190, 1.193 | 1.143–1.193 |
| Runwick Redis | normal drain-w64 | 4,100 | 3,950 | 1.038 | 1.072, 1.038, 1.019, 1.017, 1.025 | 1.017–1.072 |
| Runwick SQLite | normal drain-w64 | 3,499 | 3,381 | 1.035 | 0.898, 0.725, 1.199, 1.035, 1.230 | 0.725–1.230 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-309-gcfa90e2d | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-309-gcfa90e2d | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |
| writefloor-sqlite, runwick-sqlite, runwick-sqlite@base | v0.1.5-309-gcfa90e2d | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-pg@base--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-redis--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
| runwick-redis@base--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
| runwick-sqlite--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-sqlite@base--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-pg--normal | – | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-redis--normal | – | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
| writefloor-sqlite--normal | – | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
