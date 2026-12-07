# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · drain-w1

Process a ready backlog with one worker slot

```mermaid
xychart-beta
  title "normal drain-w1: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 952
  bar [487.9, 865.2, 606.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 480–534 | 488 | 488 | 488 | 100 | 5.7 | 6,306 | 10,072 | – | 124 | 140 | 354 | 6.2 | 8,081 | 48,254 |
| Runwick SQLite | 5 | 782–925 | 865 | 865 | 865 | 100 | 2.4 | – | – | – | 190 | – | – | 2.7 | – | 158,836 |
| Runwick Redis | 5 | 497–622 | 606 | 606 | 606 | 100 | 3.5 | 6,073 | – | 43.9 | 139 | 56.0 | 76.1 | 3.9 | 8,012 | 14,474 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 4224
  bar [3043.2, 3840.2, 2783.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 2,954–3,127 | 3,043 | 3,044 | 3,043 | 100 | 0.96 | 3,640 | 7,812 | – | 113 | 171 | 705 | 1.2 | 5,310 | 20,575 |
| Runwick SQLite | 5 | 3,218–3,890 | 3,840 | 3,840 | 3,840 | 100 | 0.49 | – | – | – | 170 | – | – | 0.72 | – | 48,400 |
| Runwick Redis | 5 | 2,668–2,811 | 2,784 | 2,784 | 2,784 | 100 | 0.74 | 3,725 | – | 10.1 | 104 | 75.7 | 170 | 1.0 | 5,494 | 8,200 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 4313
  bar [3920.8, 3420.0, 3177.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 3,698–4,078 | 3,921 | 3,924 | 3,921 | 100 | 0.85 | 3,593 | 8,144 | – | 118 | 191 | 725 | 1.1 | 5,264 | 14,648 |
| Runwick SQLite | 5 | 3,028–4,404 | 3,420 | 3,422 | 3,420 | 100 | 0.51 | – | – | – | 166 | – | – | 0.72 | – | 42,243 |
| Runwick Redis | 5 | 3,127–3,235 | 3,178 | 3,177 | 3,178 | 100 | 0.67 | 3,643 | – | 8.6 | 104 | 75.1 | 171 | 0.95 | 5,413 | 7,617 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | 3,043 → – | 3,921 → – |
| Redis | – | – | – | – | – | 2,784 → – | 3,178 → – |
| SQLite | – | – | – | – | – | 3,840 → – | 3,420 → – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--claim-ahead 32 --claims-in-flight 2`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal drain-w1 | 488 | 408 | 1.196 | 1.238, 1.290, 1.242, 1.224, 1.106 | 1.106–1.290 |
| Runwick Redis | normal drain-w1 | 606 | 461 | 1.315 | 1.084, 1.348, 1.335, 1.340, 1.277 | 1.084–1.348 |
| Runwick SQLite | normal drain-w1 | 865 | 781 | 1.108 | 1.043, 1.104, 1.184, 1.081, 1.159 | 1.043–1.184 |
| Runwick PostgreSQL | normal drain-w16 | 3,043 | 1,958 | 1.554 | 1.624, 1.597, 1.603, 1.508, 1.511 | 1.508–1.624 |
| Runwick Redis | normal drain-w16 | 2,784 | 1,969 | 1.414 | 1.343, 1.420, 1.387, 1.444, 1.427 | 1.343–1.444 |
| Runwick SQLite | normal drain-w16 | 3,840 | 3,310 | 1.160 | 1.009, 1.382, 0.963, 1.531, 1.160 | 0.963–1.531 |
| Runwick PostgreSQL | normal drain-w64 | 3,921 | 3,250 | 1.206 | 1.209, 1.166, 1.265, 1.138, 1.213 | 1.138–1.265 |
| Runwick Redis | normal drain-w64 | 3,178 | 2,897 | 1.097 | 1.079, 1.094, 1.128, 1.075, 1.138 | 1.075–1.138 |
| Runwick SQLite | normal drain-w64 | 3,420 | 3,928 | 0.871 | 1.030, 0.743, 0.969, 0.742, 1.121 | 0.742–1.121 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-pg, runwick-pg, runwick-pg@base | v0.1.5-309-gcfa90e2d | **NO** | bench-pg | postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | server_version=18.7 (Debian 18.7-1.pgdg13+5), fsync=on, synchronous_commit=on, full_page_writes=on, wal_sync_method=fdatasync, wal_level=replica, shared_buffers=128MB, max_wal_size=1GB, checkpoint_timeout=5min |
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-309-gcfa90e2d | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |
| writefloor-sqlite, runwick-sqlite, runwick-sqlite@base | v0.1.5-309-gcfa90e2d | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-pg--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-pg@base--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-redis--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz | 4 | 15,982 | cfa90e2d |
| runwick-redis@base--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz | 4 | 15,982 | cfa90e2d |
| runwick-sqlite--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
| runwick-sqlite@base--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
| writefloor-pg--normal | – | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-redis--normal | – | Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz | 4 | 15,982 | cfa90e2d |
| writefloor-sqlite--normal | – | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
