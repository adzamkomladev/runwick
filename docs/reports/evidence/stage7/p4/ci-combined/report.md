# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · drain-w1

Process a ready backlog with one worker slot

```mermaid
xychart-beta
  title "normal drain-w1: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 610
  bar [554.9]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 502–567 | 555 | 555 | 555 | 100 | 3.1 | 4,719 | – | 34.1 | 122 | 40.9 | 71.7 | 3.6 | 6,658 | 11,352 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 2188
  bar [1989.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 1,967–2,042 | 1,989 | 1,989 | 1,989 | 100 | 0.94 | 3,864 | – | 13.6 | 107 | 66.9 | 169 | 1.2 | 5,635 | 9,159 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-redis"]
  y-axis "jobs/s" 0 --> 3295
  bar [2995.8]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick Redis | 5 | 2,962–3,065 | 2,996 | 2,995 | 2,996 | 100 | 0.69 | 3,661 | – | 9.1 | 111 | 69.6 | 169 | 0.98 | 5,431 | 7,608 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | – | – | – | – | – | 1,989 → – | 2,996 → – |
| SQLite | – | – | – | – | – | – | – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--combined-finish-claim`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick Redis | normal drain-w1 | 555 | 451 | 1.230 | 1.126, 1.240, 1.243, 1.190, 1.237 | 1.126–1.243 |
| Runwick Redis | normal drain-w16 | 1,989 | 2,010 | 0.990 | 1.000, 0.990, 0.978, 1.002, 0.979 | 0.978–1.002 |
| Runwick Redis | normal drain-w64 | 2,996 | 3,111 | 0.963 | 1.014, 0.978, 0.944, 0.959, 0.964 | 0.944–1.014 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-redis, runwick-redis, runwick-redis@base | v0.1.5-309-gcfa90e2d | **NO** | bench-redis | redis@sha256:5e9ef054b1f251c142f0a53df4e3dba564aa7add60039bade65cf7e53cb8faa0 | appendonly=yes, appendfsync=always, save=save, maxmemory-policy=noeviction, no-appendfsync-on-rewrite=no, redis_version=8.2.12 |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-redis--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-redis@base--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-redis--normal | – | AMD EPYC 7763 64-Core Processor | 4 | 15,983 | cfa90e2d |
