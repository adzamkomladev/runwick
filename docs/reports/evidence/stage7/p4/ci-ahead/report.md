# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · drain-w1

Process a ready backlog with one worker slot

```mermaid
xychart-beta
  title "normal drain-w1: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 911
  bar [433.3, 368.2, 828.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 426–448 | 433 | 433 | 433 | 100 | 6.3 | 5,583 | 8,546 | – | 134 | 126 | 334 | 7.1 | 7,360 | 38,807 |
| Runwick SQLite | 5 | 299–561 | 368 | 368 | 368 | 100 | 3.0 | – | – | – | 105 | – | – | 3.4 | – | 159,124 |
| Runwick Redis | 5 | 798–842 | 828 | 828 | 828 | 100 | 2.7 | 6,058 | – | 43.5 | 150 | 52.6 | 76.1 | 2.9 | 7,997 | 15,919 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 4371
  bar [1845.9, 1940.2, 3973.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,827–1,876 | 1,846 | 1,846 | 1,846 | 100 | 1.4 | 3,616 | 7,859 | – | 108 | 157 | 720 | 1.9 | 5,289 | 22,261 |
| Runwick SQLite | 5 | 1,557–2,329 | 1,940 | 1,941 | 1,940 | 100 | 0.54 | – | – | – | 103 | – | – | 0.80 | – | 45,915 |
| Runwick Redis | 5 | 3,613–4,073 | 3,974 | 3,978 | 3,974 | 100 | 0.47 | 3,690 | – | 9.5 | 96.5 | 69.2 | 167 | 0.64 | 5,461 | 8,228 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-pg", "runwick-sqlite", "runwick-redis"]
  y-axis "jobs/s" 0 --> 5375
  bar [1976.9, 2125.9, 4886.4]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick PostgreSQL | 5 | 1,949–2,004 | 1,977 | 1,977 | 1,977 | 100 | 1.4 | 3,600 | 8,028 | – | 109 | 160 | 724 | 1.8 | 5,275 | 13,305 |
| Runwick SQLite | 5 | 1,351–2,599 | 2,126 | 2,126 | 2,126 | 100 | 0.53 | – | – | – | 109 | – | – | 0.80 | – | 43,251 |
| Runwick Redis | 5 | 4,702–5,164 | 4,886 | 4,888 | 4,886 | 100 | 0.40 | 3,640 | – | 8.6 | 93.2 | 73.4 | 171 | 0.57 | 5,411 | 7,763 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | 1,846 → – | 1,977 → – |
| Redis | – | – | – | – | – | 3,974 → – | 4,886 → – |
| SQLite | – | – | – | – | – | 1,940 → – | 2,126 → – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--claim-ahead 32`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick PostgreSQL | normal drain-w1 | 433 | 304 | 1.426 | 1.462, 1.433, 1.404, 1.431, 1.417 | 1.404–1.462 |
| Runwick Redis | normal drain-w1 | 828 | 584 | 1.418 | 1.417, 1.385, 1.460, 1.395, 1.442 | 1.385–1.460 |
| Runwick SQLite | normal drain-w1 | 368 | 457 | 0.806 | 0.626, 1.439, 0.627, 0.706, 0.892 | 0.626–1.439 |
| Runwick PostgreSQL | normal drain-w16 | 1,846 | 1,343 | 1.375 | 1.371, 1.404, 1.377, 1.375, 1.391 | 1.371–1.404 |
| Runwick Redis | normal drain-w16 | 3,974 | 2,773 | 1.433 | 1.366, 1.323, 1.467, 1.433, 1.463 | 1.323–1.467 |
| Runwick SQLite | normal drain-w16 | 1,940 | 1,557 | 1.246 | 1.165, 1.077, 1.017, 1.308, 1.110 | 1.017–1.308 |
| Runwick PostgreSQL | normal drain-w64 | 1,977 | 1,981 | 0.998 | 0.980, 1.003, 0.980, 1.012, 0.991 | 0.980–1.012 |
| Runwick Redis | normal drain-w64 | 4,886 | 4,472 | 1.093 | 1.117, 1.065, 1.064, 1.074, 1.106 | 1.064–1.117 |
| Runwick SQLite | normal drain-w64 | 2,126 | 2,188 | 0.972 | 1.322, 0.881, 0.498, 1.021, 0.847 | 0.498–1.322 |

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
| runwick-redis--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-redis@base--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-sqlite--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-sqlite@base--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-pg--normal | – | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-redis--normal | – | AMD EPYC 9V45 96-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-sqlite--normal | – | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | cfa90e2d |
