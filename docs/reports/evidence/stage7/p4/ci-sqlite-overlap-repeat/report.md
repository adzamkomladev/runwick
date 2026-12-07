# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · drain-w1

Process a ready backlog with one worker slot

```mermaid
xychart-beta
  title "normal drain-w1: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 373
  bar [339.0]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 261–553 | 339 | 339 | 339 | 100 | 3.1 | – | – | – | 99.9 | – | – | 3.5 | – | 161,790 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 1753
  bar [1593.2]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 1,369–1,848 | 1,593 | 1,594 | 1,593 | 100 | 0.60 | – | – | – | 97.7 | – | – | 0.86 | – | 48,666 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 1715
  bar [1558.7]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 1,471–2,037 | 1,559 | 1,559 | 1,559 | 100 | 0.49 | – | – | – | 93.4 | – | – | 0.77 | – | 43,611 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | 1,593 → – | 1,559 → – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--claim-ahead 32 --claims-in-flight 2`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick SQLite | normal drain-w1 | 339 | 405 | 0.838 | 0.652, 0.787, 0.812, 1.309, 1.464 | 0.652–1.464 |
| Runwick SQLite | normal drain-w16 | 1,593 | 1,615 | 0.987 | 1.099, 1.145, 0.694, 1.002, 1.361 | 0.694–1.361 |
| Runwick SQLite | normal drain-w64 | 1,559 | 1,507 | 1.034 | 0.976, 1.187, 0.964, 0.873, 1.617 | 0.873–1.617 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-sqlite, runwick-sqlite, runwick-sqlite@base | v0.1.5-309-gcfa90e2d | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-sqlite--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | cfa90e2d |
| runwick-sqlite@base--normal | runwick v0.1.5-309-gcfa90e2d | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | cfa90e2d |
| writefloor-sqlite--normal | – | AMD EPYC 9V74 80-Core Processor | 4 | 15,983 | cfa90e2d |
