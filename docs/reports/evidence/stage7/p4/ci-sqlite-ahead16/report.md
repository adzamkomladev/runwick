# Queue library benchmark

Every library ran on a fresh GitHub-hosted runner (ubuntu-24.04), either one runner per library or, in same-host mode, one runner per store with the libraries one after another and the store container recreated for each, against its own PostgreSQL 18 or Redis 8.2 (AOF, appendfsync always) container, or a local SQLite file. **normal** = a 1 KiB no-op job; **cpu** = the same job doing 50,000 SHA-256 rounds over 1 KiB (≈0.1–0.5 s of one core, depending on the language). Cells are medians over rounds. *App* = every process the benchmark started (producers + workers + driver); *Store* = the database container. *CPU ms/job* = app + store CPU time per finished job. *Wire B/job* = bytes in and out of the store container per job. Runners can differ in CPU model: see Hosts.

## normal · drain-w1

Process a ready backlog with one worker slot

```mermaid
xychart-beta
  title "normal drain-w1: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 945
  bar [859.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 763–873 | 859 | 859 | 859 | 100 | 2.4 | – | – | – | 190 | – | – | 2.7 | – | 160,063 |

## normal · drain-w16

Process a ready backlog with 16 worker slots (store-confirmed jobs finished/s from worker start)

```mermaid
xychart-beta
  title "normal drain-w16: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 3075
  bar [2795.6]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 2,619–3,636 | 2,796 | 2,797 | 2,796 | 100 | 0.62 | – | – | – | 166 | – | – | 0.87 | – | 52,255 |

## normal · drain-w64

Process a ready backlog with 64 worker slots

```mermaid
xychart-beta
  title "normal drain-w64: jobs/s"
  x-axis ["runwick-sqlite"]
  y-axis "jobs/s" 0 --> 4243
  bar [3857.3]
```

| Library | Rounds | Jobs/s range | Jobs/s | Confirmed/s, first claim | Confirmed/s, from start | Done % | Timed CPU ms/job | Timed wire B/job | Timed WAL B/job | Timed Redis cmds/job | App CPU % | Store CPU % | Store mem MB | CPU ms/job | Wire B/job | Disk write B/job |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Runwick SQLite | 5 | 3,492–3,970 | 3,857 | 3,860 | 3,857 | 100 | 0.48 | – | – | – | 171 | – | – | 0.71 | – | 43,560 |

## Baseline → target

Jobs/s, Runwick's median over complete rounds → 90% of the fastest other library in the same store and column on this host (leader in brackets). Sizes the engineering problem; the release decision uses paired runs.

| Store | Single add, 1 caller | Single add, 16 callers | Single add, 64 callers | Bulk add (native chunk) | Bulk add (100 per call) | Drain, 16 slots | Drain, 64 slots |
|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | – | – | – | – | – | – | – |
| Redis | – | – | – | – | – | – | – |
| SQLite | – | – | – | – | – | 2,796 → – | 3,857 → – |

## Head vs base (same runner)

Jobs/s medians over complete rounds of the head build and the base build, interleaved on one runner (who goes first alternates by round). Ratio > 1 means head is faster.

Head runs with extra flags: `--claim-ahead 16 --claims-in-flight 2`

| Library | Test | Head | Base | Head/base | Per-round head/base | Min–max |
|---|---|---:|---:|---:|---|---:|
| Runwick SQLite | normal drain-w1 | 859 | 750 | 1.146 | 1.059, 1.102, 1.148, 1.117, 1.177 | 1.059–1.177 |
| Runwick SQLite | normal drain-w16 | 2,796 | 3,214 | 0.870 | 0.849, 0.815, 0.833, 1.123, 0.892 | 0.815–1.123 |
| Runwick SQLite | normal drain-w64 | 3,857 | 3,650 | 1.057 | 1.075, 1.006, 1.406, 0.957, 1.221 | 0.957–1.406 |

## Run manifests

| Systems | Runwick | src identical to v0.1.5 | Store | Image digest | Durability settings |
|---|---|---|---|---|---|
| writefloor-sqlite, runwick-sqlite, runwick-sqlite@base | v0.1.5-309-gcfa90e2d | **NO** | - | – |  |

## Versions and hosts

| Run | Library version | CPU | Cores | RAM MB | Commit |
|---|---|---|---:|---:|---|
| runwick-sqlite--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
| runwick-sqlite@base--normal | runwick v0.1.5-309-gcfa90e2d | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
| writefloor-sqlite--normal | – | Intel(R) Xeon(R) 6975P-C | 4 | 15,701 | cfa90e2d |
